using System.Text;

namespace Raval.Modules.Ai.Runtime;

/// <summary>What the launch planner and the model registry need from a GGUF file's header.</summary>
public sealed record GgufInfo(
    int Version,
    string? Architecture,
    string? Name,
    string? License,
    string? SizeLabel,
    int? FileType,
    int? Layers,
    int? ContextLength,
    int? EmbeddingLength,
    int? HeadCount,
    int? HeadCountKv,
    int? KeyLength,
    int? ValueLength,
    int? PoolingType,
    bool HasChatTemplate,
    long TensorCount)
{
    /// <summary>KV-cache bytes per context token at f16 (0 when the header lacks the attention shape).</summary>
    public long KvBytesPerToken
    {
        get
        {
            if (Layers is not > 0) return 0;
            var heads = HeadCount ?? 0;
            var kv = HeadCountKv is > 0 ? HeadCountKv.Value : heads;
            var headDim = KeyLength ?? (heads > 0 && EmbeddingLength is > 0 ? EmbeddingLength.Value / heads : 0);
            var vDim = ValueLength ?? headDim;
            if (kv <= 0 || headDim <= 0) return 0;
            return (long)Layers.Value * kv * (headDim + vDim) * 2;
        }
    }

    /// <summary>Encoder-only architectures serve embeddings or reranking, never chat.</summary>
    public bool IsEncoder => Architecture is not null && (Architecture.Contains("bert", StringComparison.OrdinalIgnoreCase)
        || Architecture.Contains("roberta", StringComparison.OrdinalIgnoreCase) || Architecture is "t5encoder");

    /// <summary>llama.cpp pooling type 4 = rank (a reranker).</summary>
    public bool IsReranker => PoolingType == 4;
}

/// <summary>
/// Reads the metadata header of a GGUF model file (v2/v3): scalars are kept, arrays (the tokenizer vocabulary has
/// 100 000+ strings) are skipped without loading them. Never reads tensor data.
/// </summary>
public static class Gguf
{
    private const uint Magic = 0x46554747; // "GGUF"
    private const int MaxKeys = 100_000;
    private const long MaxString = 64L * 1024 * 1024;

    public static bool IsGguf(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            Span<byte> b = stackalloc byte[4];
            return f.Read(b) == 4 && BitConverter.ToUInt32(b) == Magic;
        }
        catch { return false; }
    }

    public static GgufInfo Read(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        return Read(f);
    }

    public static GgufInfo Read(Stream stream)
    {
        using var r = new BinaryReader(new BufferedStream(stream, 1 << 16), Encoding.UTF8, leaveOpen: true);
        if (r.ReadUInt32() != Magic) throw new InvalidDataException("این فایل یک مدل GGUF نیست.");
        var version = (int)r.ReadUInt32();
        if (version is < 2 or > 3) throw new InvalidDataException($"نسخهٔ GGUF پشتیبانی نمی‌شود ({version}).");
        var tensors = (long)r.ReadUInt64();
        var count = r.ReadUInt64();
        if (count > MaxKeys) throw new InvalidDataException("سرآیند GGUF نامعتبر است.");
        var meta = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (ulong i = 0; i < count; i++)
        {
            var key = ReadString(r, 64 * 1024);
            var type = r.ReadUInt32();
            meta[key] = ReadValue(r, type, key == "tokenizer.chat_template");
        }
        var arch = meta.GetValueOrDefault("general.architecture") as string;
        int? I(string k) => meta.GetValueOrDefault(k) switch
        {
            long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
            ulong u => (int)Math.Min(u, int.MaxValue),
            _ => null,
        };
        int? A(string suffix) => arch is null ? null : I(arch + "." + suffix);
        return new GgufInfo(version, arch, meta.GetValueOrDefault("general.name") as string, meta.GetValueOrDefault("general.license") as string,
            meta.GetValueOrDefault("general.size_label") as string, I("general.file_type"),
            A("block_count"), A("context_length"), A("embedding_length"), A("attention.head_count"), A("attention.head_count_kv"),
            A("attention.key_length"), A("attention.value_length"), A("pooling_type"),
            meta.ContainsKey("tokenizer.chat_template"), tensors);
    }

    private static string ReadString(BinaryReader r, long max)
    {
        var len = r.ReadUInt64();
        if (len > (ulong)max) throw new InvalidDataException("رشتهٔ بیش از حد بلند در سرآیند GGUF.");
        return Encoding.UTF8.GetString(r.ReadBytes((int)len));
    }

    private static void Skip(BinaryReader r, long bytes)
    {
        if (bytes <= 0) return;
        if (r.BaseStream.CanSeek) r.BaseStream.Seek(bytes, SeekOrigin.Current);
        else
        {
            var buf = new byte[Math.Min(bytes, 1 << 16)];
            while (bytes > 0) bytes -= r.Read(buf, 0, (int)Math.Min(buf.Length, bytes));
        }
    }

    private static int ScalarSize(uint type) => type switch
    {
        0 or 1 or 7 => 1,
        2 or 3 => 2,
        4 or 5 or 6 => 4,
        10 or 11 or 12 => 8,
        _ => -1,
    };

    private static object? ReadValue(BinaryReader r, uint type, bool keepPresenceOnly)
    {
        switch (type)
        {
            case 0: return (long)r.ReadByte();
            case 1: return (long)r.ReadSByte();
            case 2: return (long)r.ReadUInt16();
            case 3: return (long)r.ReadInt16();
            case 4: return (long)r.ReadUInt32();
            case 5: return (long)r.ReadInt32();
            case 6: return (double)r.ReadSingle();
            case 7: return r.ReadByte() != 0;
            case 10: return r.ReadUInt64();
            case 11: return r.ReadInt64();
            case 12: return r.ReadDouble();
            case 8:
            {
                var len = r.ReadUInt64();
                if (len > MaxString) throw new InvalidDataException("رشتهٔ بیش از حد بلند در سرآیند GGUF.");
                if (keepPresenceOnly || len > 4096)
                {
                    Skip(r, (long)len);
                    return "";
                }
                return Encoding.UTF8.GetString(r.ReadBytes((int)len));
            }
            case 9:
            {
                var elem = r.ReadUInt32();
                var n = r.ReadUInt64();
                if (n > 100_000_000) throw new InvalidDataException("آرایهٔ بیش از حد بزرگ در سرآیند GGUF.");
                if (elem == 8)
                    for (ulong i = 0; i < n; i++)
                    {
                        var len = r.ReadUInt64();
                        if (len > MaxString) throw new InvalidDataException("رشتهٔ بیش از حد بلند در سرآیند GGUF.");
                        Skip(r, (long)len);
                    }
                else
                {
                    var size = ScalarSize(elem);
                    if (size < 0) throw new InvalidDataException("نوع آرایهٔ ناشناخته در سرآیند GGUF.");
                    Skip(r, (long)n * size);
                }
                return null;
            }
            default: throw new InvalidDataException($"نوع مقدار ناشناخته در سرآیند GGUF ({type}).");
        }
    }

    /// <summary>Writes a minimal GGUF header (tests and diagnostics): scalars and string arrays, no tensors.</summary>
    public static void WriteHeader(Stream s, IReadOnlyDictionary<string, object> meta, long tensorCount = 0)
    {
        using var w = new BinaryWriter(s, Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(3u);
        w.Write((ulong)tensorCount);
        w.Write((ulong)meta.Count);
        void Str(string v)
        {
            var b = Encoding.UTF8.GetBytes(v);
            w.Write((ulong)b.Length);
            w.Write(b);
        }
        foreach (var (k, v) in meta)
        {
            Str(k);
            switch (v)
            {
                case string sv: w.Write(8u); Str(sv); break;
                case int iv: w.Write(4u); w.Write((uint)iv); break;
                case uint uv: w.Write(4u); w.Write(uv); break;
                case long lv: w.Write(11u); w.Write(lv); break;
                case float fv: w.Write(6u); w.Write(fv); break;
                case bool bv: w.Write(7u); w.Write((byte)(bv ? 1 : 0)); break;
                case string[] arr:
                    w.Write(9u); w.Write(8u); w.Write((ulong)arr.Length);
                    foreach (var a in arr) Str(a);
                    break;
                case int[] ints:
                    w.Write(9u); w.Write(5u); w.Write((ulong)ints.Length);
                    foreach (var a in ints) w.Write(a);
                    break;
                default: throw new ArgumentException($"unsupported GGUF test value {v.GetType().Name}");
            }
        }
    }
}

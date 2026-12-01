using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Raval.App.Install;

/// <summary>One local model in models.json. Keys other modules add (runtime parameters) are kept as they are.</summary>
internal sealed class ModelEntry
{
    public string Name { get; set; } = "";
    /// <summary>File name inside the models folder.</summary>
    public string File { get; set; } = "";
    /// <summary>chat | chatLarge | embed | rerank</summary>
    public string Role { get; set; } = "chat";
    public string? Sha256 { get; set; }
    public long SizeBytes { get; set; }
    public long? ContextLength { get; set; }
    public string? License { get; set; }
    public bool Active { get; set; }

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>
/// &lt;data&gt;\models\models.json — the local models the AI runtime (llama.cpp) may load:
/// <c>{ "models": [ { "name", "file", "role": "chat|chatLarge|embed|rerank", "sha256", "sizeBytes", "contextLength",
/// "license", "active" } ] }</c>. At most one active model per role. Written by `raval setup` (models next to the
/// installer), `raval models import` and the AI administration page.
/// </summary>
internal sealed class ModelsManifest
{
    public const string FileName = "models.json";
    public static readonly string[] Roles = ["chat", "chatLarge", "embed", "rerank"];

    public List<ModelEntry> Models { get; set; } = [];

    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static ModelsManifest Parse(string json)
    {
        try
        {
            var m = JsonSerializer.Deserialize<ModelsManifest>(json, Json) ?? new ModelsManifest();
            m.Models ??= [];
            foreach (var e in m.Models)
            {
                e.Role = NormalizeRole(e.Role, strict: false);
                FromRegistryNames(e);
            }
            return m;
        }
        catch (JsonException e) { throw new SetupException($"{FileName} is not valid JSON: {e.Message}"); }
    }

    /// <summary>
    /// The AI runtime's registry (Modules/Ai/Runtime/ModelRegistry) writes the same file with its own spellings —
    /// "size", "trainCtx" (from the GGUF header), "licence" — and drops "sizeBytes"/"contextLength"/"license" when it
    /// saves. Those keys stay in <see cref="ModelEntry.Extra"/> (written back unchanged); they fill what is missing here.
    /// </summary>
    private static void FromRegistryNames(ModelEntry e)
    {
        if (e.Extra is null) return;
        if (e.SizeBytes <= 0 && e.Extra.TryGetValue("size", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes))
            e.SizeBytes = bytes;
        if (e.ContextLength is null && e.Extra.TryGetValue("trainCtx", out var ctx) && ctx.ValueKind == JsonValueKind.Number && ctx.TryGetInt64(out var n) && n > 0)
            e.ContextLength = n;
        if (string.IsNullOrWhiteSpace(e.License) && e.Extra.TryGetValue("licence", out var licence) && licence.ValueKind == JsonValueKind.String)
            e.License = licence.GetString();
    }

    public static ModelsManifest Load(string modelsDir)
    {
        var file = Path.Combine(modelsDir, FileName);
        return File.Exists(file) ? Parse(File.ReadAllText(file)) : new ModelsManifest();
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public void Save(string modelsDir)
    {
        Directory.CreateDirectory(modelsDir);
        var file = Path.Combine(modelsDir, FileName);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, ToJson() + Environment.NewLine, new UTF8Encoding(false));
        File.Move(tmp, file, overwrite: true);
    }

    public ModelEntry? Find(string file) => Models.FirstOrDefault(m => m.File.Equals(Path.GetFileName(file), StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds the model or updates the entry of the same file (its activation and extra keys are kept unless
    /// <paramref name="model"/> is active).</summary>
    public ModelEntry Upsert(ModelEntry model)
    {
        var existing = Find(model.File);
        if (existing is null)
        {
            if (Models.Any(m => m.Name.Equals(model.Name, StringComparison.OrdinalIgnoreCase)))
                model.Name = $"{model.Name}-{Models.Count + 1}";
            Models.Add(model);
            if (model.Active) Activate(model);
            return model;
        }
        existing.Name = string.IsNullOrWhiteSpace(model.Name) ? existing.Name : model.Name;
        existing.Role = model.Role;
        existing.Sha256 = model.Sha256 ?? existing.Sha256;
        existing.SizeBytes = model.SizeBytes > 0 ? model.SizeBytes : existing.SizeBytes;
        existing.ContextLength = model.ContextLength ?? existing.ContextLength;
        existing.License = model.License ?? existing.License;
        if (model.Active) Activate(existing);
        return existing;
    }

    /// <summary>Makes <paramref name="model"/> the active model of its role (the others of that role become inactive).</summary>
    public void Activate(ModelEntry model)
    {
        foreach (var m in Models.Where(m => m.Role == model.Role)) m.Active = false;
        model.Active = true;
    }

    /// <summary>For each role without an active model whose file is present, activates one: on a laptop (model tier
    /// "lite") the smallest chat model, on servers the largest that fits the memory; the first model of other roles.</summary>
    public List<ModelEntry> EnsureActive(string modelTier, long ramMb, Func<ModelEntry, bool> present)
    {
        var activated = new List<ModelEntry>();
        foreach (var role in Roles)
        {
            var candidates = Models.Where(m => m.Role == role && present(m)).ToList();
            if (candidates.Count == 0 || candidates.Any(m => m.Active)) continue;
            ModelEntry pick;
            if (role is "chat" or "chatLarge")
            {
                var share = role == "chatLarge" ? 0.5 : modelTier == "large" ? 0.4 : 0.3;
                var budget = (long)(ramMb * 1024L * 1024L * share);
                var bySize = candidates.OrderBy(m => m.SizeBytes).ToList();
                pick = modelTier == "lite" ? bySize[0] : bySize.LastOrDefault(m => m.SizeBytes <= budget) ?? bySize[0];
            }
            else pick = candidates.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).First();
            Activate(pick);
            activated.Add(pick);
        }
        return activated;
    }

    public static string NormalizeRole(string? role, bool strict = true)
    {
        var r = (role ?? "").Trim();
        foreach (var known in Roles)
            if (known.Equals(r, StringComparison.OrdinalIgnoreCase)) return known;
        if (r.Equals("embedding", StringComparison.OrdinalIgnoreCase) || r.Equals("embeddings", StringComparison.OrdinalIgnoreCase)) return "embed";
        if (r.Equals("reranker", StringComparison.OrdinalIgnoreCase)) return "rerank";
        if (r.Equals("chat-large", StringComparison.OrdinalIgnoreCase) || r.Equals("large", StringComparison.OrdinalIgnoreCase)) return "chatLarge";
        if (strict) throw new UsageException($"role '{role}' is not one of {string.Join(", ", Roles)}");
        return r.Length == 0 ? "chat" : r;
    }

    /// <summary>The role a model file most likely has: rerankers and embedding models by name and GGUF metadata, else chat.</summary>
    public static string InferRole(string fileName, GgufInfo? info)
    {
        var n = (Path.GetFileNameWithoutExtension(fileName) + " " + info?.Name).ToLowerInvariant();
        if (n.Contains("rerank") || info?.PoolingType == 4) return "rerank";
        if (info?.PoolingType is > 0) return "embed";
        if (info?.Architecture is "bert" or "nomic-bert" or "nomic-bert-moe" or "jina-bert-v2" or "jina-bert-v3" or "modern-bert" or "neo-bert" or "t5encoder") return "embed";
        if (n.Contains("embed") || n.Contains("bge-") || n.Contains("e5-") || n.Contains("gte-") || n.Contains("minilm")) return "embed";
        return "chat";
    }

    /// <summary>A manifest name from a file name: "Qwen3-1.7B-Q4_K_M.gguf" → "qwen3-1.7b-q4_k_m".</summary>
    public static string NameFromFile(string file) => Path.GetFileNameWithoutExtension(file).Trim().ToLowerInvariant().Replace(' ', '-');
}

/// <summary>Copies model files into the models folder, computing SHA-256 on the way (multi-gigabyte files are streamed).</summary>
internal static class ModelFiles
{
    /// <summary>Copies <paramref name="source"/> to <paramref name="destination"/> unless an identical file is there already;
    /// returns the SHA-256 (hex, lower case). A given <paramref name="expectedSha256"/> must match.</summary>
    public static string CopyVerified(string source, string destination, string? expectedSha256, InstallLog? log, bool trustExisting = true)
    {
        var src = new FileInfo(source);
        if (!src.Exists) throw new SetupException($"model file not found: {source}");
        var dst = new FileInfo(destination);
        if (Path.GetFullPath(src.FullName).Equals(Path.GetFullPath(dst.FullName), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return Verify(Sha256Of(source, log), expectedSha256, source);
        if (dst.Exists && dst.Length == src.Length && trustExisting && expectedSha256 is not null)
        {
            log?.Info($"{dst.Name} is already in the models folder ({FormatSize(dst.Length)})");
            return expectedSha256.ToLowerInvariant();
        }
        Directory.CreateDirectory(dst.DirectoryName!);
        var part = destination + ".part";
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[4 * 1024 * 1024];
        long done = 0;
        var nextReport = 0.1;
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
        using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.SequentialScan))
        {
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer, 0, n);
                output.Write(buffer, 0, n);
                done += n;
                if (src.Length > 256L * 1024 * 1024 && done >= src.Length * nextReport)
                {
                    log?.Info($"copying {src.Name}: {(int)(100.0 * done / src.Length)}%");
                    nextReport += 0.1;
                }
            }
        }
        var sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        try { Verify(sha, expectedSha256, source); }
        catch { File.Delete(part); throw; }
        File.Move(part, destination, overwrite: true);
        log?.Info($"{src.Name} copied ({FormatSize(src.Length)}, sha256 {sha})");
        return sha;
    }

    private static string Verify(string actual, string? expected, string source)
    {
        if (expected is not null && !actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new SetupException($"{source}: SHA-256 {actual} does not match the expected {expected} (damaged or a different file)");
        return actual;
    }

    public static string Sha256Of(string file, InstallLog? log = null)
    {
        log?.Info($"computing SHA-256 of {Path.GetFileName(file)}");
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.0} KB",
        _ => $"{bytes} B",
    };
}

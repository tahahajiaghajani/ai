using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Raval.App;
using Raval.Core.Http;

namespace Raval.Modules.Ai.Runtime;

/// <summary>Model roles of the bundled runtime (one llama-server process each).</summary>
public static class ModelRoles
{
    public const string Chat = "chat";
    public const string ChatLarge = "chatLarge";
    public const string Embed = "embed";
    public const string Rerank = "rerank";
    public static readonly string[] All = [Chat, ChatLarge, Embed, Rerank];
    public static int Index(string role) => Array.IndexOf(All, role);
    public static bool Valid(string? role) => role is not null && All.Contains(role);

    public static string Title(string role) => role switch
    {
        Chat => "گفتگو",
        ChatLarge => "گفتگوی بزرگ",
        Embed => "بردار معنایی (embedding)",
        Rerank => "رتبه‌بندی دوباره (rerank)",
        _ => role,
    };
}

/// <summary>Hardware tiers a model suits (HardwareProfile.ModelTier): lite (laptop, ≤4B), standard (7–14B), large.</summary>
public static class ModelTiers
{
    public static readonly string[] All = ["lite", "standard", "large"];
    public static int Rank(string? tier) => Math.Max(0, Array.IndexOf(All, tier ?? "standard"));

    public static string FromSize(long bytes, string role) =>
        role is ModelRoles.Embed or ModelRoles.Rerank ? "lite"
        : bytes < 3_500L * 1024 * 1024 ? "lite"
        : bytes < 10_500L * 1024 * 1024 ? "standard"
        : "large";
}

/// <summary>
/// One entry of &lt;data&gt;/models/models.json. The installer (or an administrator) writes at least name, file and role;
/// everything else is optional and filled in from the GGUF header and the file itself.
/// </summary>
public sealed class ModelEntry
{
    /// <summary>Unique id [a-z0-9._-]; the runtime serves the model under this name (--alias).</summary>
    public string Name { get; set; } = "";
    public string? Title { get; set; }
    /// <summary>File name inside the models folder (sub-folders allowed with "/").</summary>
    public string File { get; set; } = "";
    /// <summary>chat | chatLarge | embed | rerank</summary>
    public string Role { get; set; } = ModelRoles.Chat;
    /// <summary>Largest context per slot to use (default: the model's trained context).</summary>
    public int? Ctx { get; set; }
    public string? Sha256 { get; set; }
    public long? Size { get; set; }
    /// <summary>The spelling of <see cref="Size"/> that `raval setup`, `raval models import` and the model pack
    /// (packaging/scripts/fetch-deps.ps1) write (App/Cli/ModelsManifest).</summary>
    [JsonPropertyName("sizeBytes")] public long? SizeBytesAlias { get => null; set { if (value is > 0) Size ??= value; } }
    public string? Licence { get; set; }
    /// <summary>Accepted spelling variant of <see cref="Licence"/> in hand-written manifests.</summary>
    [JsonPropertyName("license")] public string? LicenseAlias { get => null; set { if (!string.IsNullOrWhiteSpace(value)) Licence ??= value; } }
    /// <summary>lite | standard | large — the smallest hardware tier the model is meant for.</summary>
    public string? Tier { get; set; }
    /// <summary>Embedding size (embed role).</summary>
    public int? Dims { get; set; }
    /// <summary>Extra llama-server arguments for this model (e.g. ["--jinja"]).</summary>
    public List<string>? Args { get; set; }
    /// <summary>The model of its role the runtime starts (one per role).</summary>
    public bool Active { get; set; }
    /// <summary>installer | upload | folder | cli</summary>
    public string? Source { get; set; }
    public DateTime? AddedAt { get; set; }
    public DateTime? VerifiedAt { get; set; }
    /// <summary>ok | hashing | missing | corrupt | invalid (computed; "corrupt" is kept until verified again).</summary>
    public string? Status { get; set; }
    public string? Error { get; set; }
    // ---- from the GGUF header (cached)
    public string? Architecture { get; set; }
    public int? Layers { get; set; }
    public int? TrainCtx { get; set; }
    public long? KvBytesPerToken { get; set; }
    public int? EmbeddingLength { get; set; }
    public string? SizeLabel { get; set; }

    [JsonIgnore] public long SizeBytes => Size ?? 0;
}

public sealed class ModelsManifest
{
    public int Version { get; set; } = 1;
    public List<ModelEntry> Models { get; set; } = [];
}

public sealed record ModelFile(string File, long Size, bool Gguf, string SuggestedRole, string SuggestedName);

public sealed record ModelImport(string? Name, string? Title, string? Role, string? Licence, string? Tier, int? Ctx, List<string>? Args, bool? Activate);

/// <summary>
/// The local models: <c>&lt;data&gt;/models/*.gguf</c> and their manifest <c>models.json</c>. Models are imported
/// from an upload, a file already in the folder (copied by the installer) or a path (CLI); each gets a SHA-256, a
/// role and its GGUF facts. Unlisted GGUF files found in the folder are registered automatically (hashed in the
/// background). One model per role is active. Usable without the server (the CLI constructs it from
/// <see cref="RavalOptions"/>).
/// </summary>
public sealed partial class ModelRegistry
{
    public const string ManifestName = "models.json";
    private static readonly JsonSerializerOptions FileJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ILogger? _log;
    private readonly string _profileTier;
    private ModelsManifest _manifest = new();
    private DateTime _manifestWrite;
    private readonly HashSet<string> _hashing = new(StringComparer.OrdinalIgnoreCase);

    public ModelRegistry(RavalOptions options, ILogger<ModelRegistry>? log = null, string profileTier = "standard")
    {
        Dir = options.ModelsDir;
        _log = log;
        _profileTier = profileTier;
    }

    public string Dir { get; }
    public string ManifestPath => Path.Combine(Dir, ManifestName);
    public event Action? Changed;
    /// <summary>Why models.json could not be read (null when it was). While set, nothing is written to it.</summary>
    public string? ManifestError => _manifestError;
    private volatile string? _manifestError;

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,79}$")] private static partial Regex NameRegex();
    [GeneratedRegex(@"-(\d{5})-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase)] private static partial Regex ShardRegex();

    // ------------------------------------------------------------------------------------------------ reading

    /// <summary>Entries with their current status (re-reads models.json when it changed on disk).</summary>
    public async Task<IReadOnlyList<ModelEntry>> List(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            LoadIfChanged();
            return _manifest.Models.Select(Clone).ToList();
        }
        finally { _lock.Release(); }
    }

    /// <summary>The model a role runs: the entry marked active, else the best usable one for this hardware.</summary>
    public ModelEntry? Active(string role)
    {
        _lock.Wait();
        try
        {
            LoadIfChanged();
            var usable = _manifest.Models.Where(m => m.Role == role && Usable(m)).ToList();
            var active = usable.FirstOrDefault(m => m.Active);
            if (active is not null) return Clone(active);
            if (_manifest.Models.Any(m => m.Role == role && m.Active)) return null; // the chosen one is not usable
            var fit = usable.Where(m => ModelTiers.Rank(m.Tier) <= ModelTiers.Rank(_profileTier)).OrderByDescending(m => m.SizeBytes).FirstOrDefault()
                      ?? usable.OrderBy(m => m.SizeBytes).FirstOrDefault();
            return fit is null ? null : Clone(fit);
        }
        finally { _lock.Release(); }
    }

    public string PathOf(ModelEntry m) => Path.GetFullPath(Path.Combine(Dir, m.File.Replace('/', Path.DirectorySeparatorChar)));

    private bool Usable(ModelEntry m) => m.Status is not ("missing" or "corrupt" or "invalid") && System.IO.File.Exists(PathOf(m));

    /// <summary>GGUF files in the folder that no entry lists (shards after the first are part of their model).</summary>
    public IReadOnlyList<ModelFile> UnlistedFiles()
    {
        _lock.Wait();
        try
        {
            LoadIfChanged();
            // an unreadable models.json lists nothing we can trust: every file would look unlisted
            if (_manifestError is not null) return [];
            return ScanFolder().Where(f => !_manifest.Models.Any(m => Same(m.File, f))).Select(Describe).ToList();
        }
        finally { _lock.Release(); }
    }

    private IEnumerable<string> ScanFolder()
    {
        if (!Directory.Exists(Dir)) yield break;
        foreach (var path in Directory.EnumerateFiles(Dir, "*.gguf", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.')) continue;
            var shard = ShardRegex().Match(name);
            if (shard.Success && shard.Groups[1].Value != "00001") continue;
            yield return Path.GetRelativePath(Dir, path).Replace(Path.DirectorySeparatorChar, '/');
        }
    }

    private static bool Same(string a, string b) => string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private ModelFile Describe(string file)
    {
        var path = Path.Combine(Dir, file);
        GgufInfo? info = null;
        try { info = Gguf.Read(path); } catch { /* not a valid model */ }
        var size = FileSize(path);
        return new ModelFile(file, size, info is not null, GuessRole(file, info), SuggestName(file));
    }

    /// <summary>Size of a model, all shards together.</summary>
    private static long FileSize(string path)
    {
        try
        {
            var name = Path.GetFileName(path);
            var shard = ShardRegex().Match(name);
            if (!shard.Success) return new FileInfo(path).Length;
            var prefix = name[..shard.Index];
            return Directory.EnumerateFiles(Path.GetDirectoryName(path)!, prefix + "-*-of-" + shard.Groups[2].Value + ".gguf").Sum(f => new FileInfo(f).Length);
        }
        catch { return 0; }
    }

    public static string GuessRole(string file, GgufInfo? info)
    {
        var n = file.ToLowerInvariant();
        if (n.Contains("rerank") || info?.IsReranker == true) return ModelRoles.Rerank;
        if (n.Contains("embed") || n.Contains("bge-m3") || n.Contains("e5-") || n.Contains("gte-") || info?.IsEncoder == true) return ModelRoles.Embed;
        return ModelRoles.Chat;
    }

    public static string SuggestName(string file)
    {
        var baseName = Path.GetFileName(file);
        var shard = ShardRegex().Match(baseName);
        baseName = shard.Success ? baseName[..shard.Index]
            : baseName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? baseName[..^5] : baseName;
        return CleanName(baseName);
    }

    /// <summary>A valid model id from any text: lower case, [a-z0-9._-], at most 80 characters.</summary>
    public static string CleanName(string text)
    {
        var s = Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9._-]+", "-").Trim('-', '.', '_');
        if (s.Length == 0) s = "model";
        if (!char.IsAsciiLetterOrDigit(s[0])) s = "m" + s;
        return s.Length > 80 ? s[..80].TrimEnd('-', '.', '_') : s;
    }

    private void LoadIfChanged()
    {
        var path = ManifestPath;
        var stamp = System.IO.File.Exists(path) ? System.IO.File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        if (stamp == _manifestWrite && _manifestWrite != default) { RefreshStatus(); return; }
        var previous = _manifestWrite;
        _manifestWrite = stamp;
        ModelsManifest manifest = new();
        if (stamp != DateTime.MinValue)
        {
            try { manifest = JsonSerializer.Deserialize<ModelsManifest>(System.IO.File.ReadAllText(path), FileJson) ?? new(); }
            catch (Exception e)
            {
                // keep the last good list (empty at start-up) and never write over the file: it holds the roles, the
                // active choices, the installer's SHA-256 values and arguments the administrator has to fix, not lose
                _manifestError = "فایل فهرست مدل‌ها (models.json) خوانده نشد؛ تا آن را درست نکنید چیزی در آن نوشته نمی‌شود. " + e.Message;
                _log?.LogError(e, "models.json could not be read; keeping the last good list and writing nothing until it is fixed");
                return;
            }
        }
        _manifestError = null;
        // only files inside the models folder (a hand-edited "../" never reaches the rest of the disk)
        manifest.Models = manifest.Models.Where(m => !string.IsNullOrWhiteSpace(m.File)
            && IsInside(Dir, Path.GetFullPath(Path.Combine(Dir, m.File.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar))))).ToList();
        foreach (var m in manifest.Models)
        {
            m.File = m.File.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(m.Name)) m.Name = SuggestName(m.File);
            else if (!NameRegex().IsMatch(m.Name)) m.Name = CleanName(m.Name);
            if (!ModelRoles.Valid(m.Role)) m.Role = ModelRoles.Chat;
        }
        // names unique; one active per role
        foreach (var dup in manifest.Models.GroupBy(m => m.Name).Where(g => g.Count() > 1))
            foreach (var (m, i) in dup.Skip(1).Select((m, i) => (m, i))) m.Name = $"{m.Name}-{i + 2}";
        foreach (var g in manifest.Models.GroupBy(m => m.Role))
            foreach (var extra in g.Where(m => m.Active).Skip(1)) extra.Active = false;
        _manifest = manifest;
        RefreshStatus();
        // written by someone else since we last read it (a hand edit, `raval models import`, a file fixed after an
        // error): the runtime follows it as it follows our own changes
        if (stamp != DateTime.MinValue && previous != default) RaiseChanged();
    }

    private void RaiseChanged() => _ = Task.Run(() =>
    {
        try { Changed?.Invoke(); }
        catch (Exception e) { _log?.LogWarning(e, "models change listener failed"); }
    });

    /// <summary>Fills missing facts (size, GGUF header) and the status of each entry.</summary>
    private void RefreshStatus()
    {
        var dirty = false;
        foreach (var m in _manifest.Models)
        {
            var path = PathOf(m);
            if (!System.IO.File.Exists(path))
            {
                if (m.Status != "missing") { m.Status = "missing"; m.Error = "فایل مدل در پوشهٔ مدل‌ها نیست."; }
                continue;
            }
            if (m.Status == "missing") { m.Status = null; m.Error = null; }
            if (m.Size is null or 0) { m.Size = FileSize(path); dirty = true; }
            if (m.Architecture is null && m.Status != "invalid")
            {
                try
                {
                    var info = Gguf.Read(path);
                    Apply(m, info);
                    dirty = true;
                }
                catch (Exception e)
                {
                    m.Status = "invalid";
                    m.Error = "سرآیند فایل GGUF خوانده نشد: " + e.Message;
                }
            }
            m.Tier ??= ModelTiers.FromSize(m.SizeBytes, m.Role);
            if (m.Sha256 is null && m.Status is null or "ok" or "hashing") m.Status = _hashing.Contains(m.File) ? "hashing" : "unverified";
            else if (m.Status is null) m.Status = "ok";
        }
        if (dirty) TrySave();
    }

    private static void Apply(ModelEntry m, GgufInfo info)
    {
        m.Architecture = info.Architecture ?? "unknown";
        m.Layers = info.Layers;
        m.TrainCtx = info.ContextLength;
        m.KvBytesPerToken = info.KvBytesPerToken > 0 ? info.KvBytesPerToken : null;
        m.EmbeddingLength = info.EmbeddingLength;
        m.SizeLabel = info.SizeLabel;
        m.Licence ??= info.License;
        m.Title ??= info.Name;
        if (m.Role == ModelRoles.Embed) m.Dims ??= info.EmbeddingLength;
    }

    // ------------------------------------------------------------------------------------------------ changes

    private void TrySave()
    {
        if (_manifestError is not null) return;
        try { Save(); }
        catch (Exception e) { _log?.LogWarning(e, "models.json could not be written"); }
    }

    private void Save()
    {
        if (_manifestError is { } unreadable) throw ApiException.Conflict(unreadable, "models_manifest_unreadable");
        Directory.CreateDirectory(Dir);
        var copy = new ModelsManifest
        {
            Version = 1,
            Models = _manifest.Models.Select(m =>
            {
                var c = Clone(m);
                if (c.Status is not "corrupt") { c.Status = null; c.Error = null; }
                return c;
            }).ToList(),
        };
        var tmp = ManifestPath + ".tmp";
        System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(copy, FileJson));
        System.IO.File.Move(tmp, ManifestPath, overwrite: true);
        _manifestWrite = System.IO.File.GetLastWriteTimeUtc(ManifestPath);
    }

    /// <summary>Runs a change of the list and saves it — all or nothing: when the change or the save fails, the list in
    /// memory goes back to what it was (it is not read again while models.json keeps its timestamp) and
    /// <paramref name="undo"/> reverts what the change did on disk.</summary>
    private async Task<T> Change<T>(Func<T> change, CancellationToken ct, Action? undo = null)
    {
        T result;
        await _lock.WaitAsync(ct);
        try
        {
            LoadIfChanged();
            if (_manifestError is { } unreadable) throw ApiException.Conflict(unreadable, "models_manifest_unreadable");
            var before = new ModelsManifest { Version = _manifest.Version, Models = _manifest.Models.Select(Clone).ToList() };
            try
            {
                result = change();
                Save();
            }
            catch
            {
                _manifest = before;
                undo?.Invoke();
                throw;
            }
        }
        finally { _lock.Release(); }
        Changed?.Invoke();
        return result;
    }

    /// <summary>Is a full path inside the models folder — not the folder itself, nor a sibling whose name starts the same
    /// way ("models-old")? Letter case counts except on Windows.</summary>
    internal static bool IsInside(string dir, string fullPath) =>
        fullPath.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private ModelEntry Find(string name) =>
        _manifest.Models.FirstOrDefault(m => m.Name == name) ?? throw ApiException.NotFound("مدل پیدا نشد.");

    /// <summary>Registers a GGUF file already inside the models folder (installer copy or manual copy).</summary>
    public async Task<ModelEntry> RegisterExisting(string file, ModelImport import, string source = "folder", CancellationToken ct = default)
    {
        file = file.Replace('\\', '/').TrimStart('/');
        // a path relative to the models folder: a drive path ("C:/…/models-old/x.gguf") would replace it in Combine
        var path = Path.GetFullPath(Path.Combine(Dir, file));
        if (Path.IsPathRooted(file) || !IsInside(Dir, path) || file.Contains(".."))
            throw ApiException.BadRequest("فایل باید داخل پوشهٔ مدل‌ها باشد.");
        if (!System.IO.File.Exists(path)) throw ApiException.NotFound("فایل در پوشهٔ مدل‌ها پیدا نشد.");
        var info = ReadGguf(path);
        var entry = await Change(() => Add(file, info, import, source, sha256: null), ct);
        StartHashing(entry.File);
        return entry;
    }

    /// <summary>Copies (or moves) a GGUF file from anywhere into the models folder and registers it (CLI).</summary>
    public async Task<ModelEntry> ImportFile(string sourcePath, ModelImport import, bool move = false, CancellationToken ct = default)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        if (!System.IO.File.Exists(sourcePath)) throw ApiException.NotFound("فایل پیدا نشد.");
        var info = ReadGguf(sourcePath);
        Directory.CreateDirectory(Dir);
        var fileName = SafeFileName(Path.GetFileName(sourcePath));
        var target = Path.Combine(Dir, fileName);
        if (Path.GetFullPath(target) == sourcePath)
        {
            var inPlace = await Hash(sourcePath, ct);
            return await Change(() => Add(fileName, info, import, "cli", inPlace), ct);
        }
        if (System.IO.File.Exists(target)) throw ApiException.Conflict("فایلی با همین نام در پوشهٔ مدل‌ها هست.");
        var tmp = Path.Combine(Dir, "." + Guid.NewGuid().ToString("N") + ".part");
        if (move && Path.GetPathRoot(sourcePath) == Path.GetPathRoot(Path.GetFullPath(Dir)))
        {
            // moved, not copied: into the folder under a temporary name, then in with its registration — and back to
            // where it was when the registration is refused
            System.IO.File.Move(sourcePath, tmp);
            try
            {
                var sha = await Hash(tmp, ct);
                return await AddMovedIn(tmp, target, () => Add(fileName, info, import, "cli", sha), ct);
            }
            catch
            {
                try { System.IO.File.Move(tmp, sourcePath); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log?.LogWarning(e, "model {File} not moved back", sourcePath); }
                throw;
            }
        }
        try
        {
            string sha;
            await using (var src = System.IO.File.OpenRead(sourcePath))
                sha = await CopyHashing(src, tmp, ct);
            var entry = await AddMovedIn(tmp, target, () => Add(fileName, info, import, "cli", sha), ct);
            // the copy is registered: only now may the original go
            if (move)
                try { System.IO.File.Delete(sourcePath); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log?.LogWarning(e, "imported model {File} not deleted from its old place", sourcePath); }
            return entry;
        }
        finally { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); }
    }

    /// <summary>Saves an uploaded model (streamed, hashed on the way) into the models folder and registers it.</summary>
    public async Task<ModelEntry> SaveUpload(Stream content, string fileName, ModelImport import, long? expectedLength, CancellationToken ct = default)
    {
        fileName = SafeFileName(fileName);
        if (!fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) throw ApiException.BadRequest("فقط فایل مدل GGUF (‎.gguf) پذیرفته می‌شود.");
        Directory.CreateDirectory(Dir);
        var target = Path.Combine(Dir, fileName);
        if (System.IO.File.Exists(target)) throw ApiException.Conflict("فایلی با همین نام در پوشهٔ مدل‌ها هست.");
        if (expectedLength is > 0)
        {
            var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Dir))!).AvailableFreeSpace;
            if (free < expectedLength.Value + 512L * 1024 * 1024) throw ApiException.BadRequest("فضای خالی دیسک برای این مدل کافی نیست.");
        }
        var tmp = Path.Combine(Dir, "." + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            var sha = await CopyHashing(content, tmp, ct);
            var info = ReadGguf(tmp);
            return await AddMovedIn(tmp, target, () => Add(fileName, info, import, "upload", sha), ct);
        }
        finally { if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp); }
    }

    /// <summary>Moves a new model file to its place in the folder and registers it, as one change under the registry's
    /// lock: when the registration is refused (role, name, an embedding model as a chat model…) or cannot be saved, the
    /// file goes back where it came from — no unlisted file is left to block a retry ("a file with this name exists")
    /// or to be registered with guessed values at the next start.</summary>
    private Task<ModelEntry> AddMovedIn(string from, string target, Func<ModelEntry> register, CancellationToken ct)
    {
        var moved = false;
        return Change(() =>
        {
            try { System.IO.File.Move(from, target); }
            catch (IOException) when (System.IO.File.Exists(target)) { throw ApiException.Conflict("فایلی با همین نام در پوشهٔ مدل‌ها هست."); }
            moved = true;
            return register();
        }, ct, undo: () =>
        {
            if (!moved) return;
            try { System.IO.File.Move(target, from); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log?.LogWarning(e, "refused model {File} not moved back", target); }
        });
    }

    private static GgufInfo ReadGguf(string path)
    {
        try { return Gguf.Read(path); }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or IOException)
        {
            throw ApiException.BadRequest("فایل یک مدل GGUF معتبر نیست: " + e.Message);
        }
    }

    private static string SafeFileName(string name)
    {
        name = Path.GetFileName(name.Replace('\\', '/'));
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimStart('.');
        if (name.Length == 0 || name.Length > 200) throw ApiException.BadRequest("نام فایل نامعتبر است.");
        return name;
    }

    private ModelEntry Add(string file, GgufInfo info, ModelImport import, string source, string? sha256)
    {
        if (_manifest.Models.Any(m => Same(m.File, file))) throw ApiException.Conflict("این فایل قبلاً ثبت شده است.");
        var role = import.Role ?? GuessRole(file, info);
        if (!ModelRoles.Valid(role)) throw ApiException.Validation(new Dictionary<string, string[]> { ["role"] = ["نقش باید chat، chatLarge، embed یا rerank باشد."] });
        LlamaServerArgs.Validate(import.Args, "args");
        if (role is ModelRoles.Chat or ModelRoles.ChatLarge && info.IsEncoder)
            throw ApiException.BadRequest("این مدل یک مدل embedding/rerank است و برای گفتگو به کار نمی‌رود.");
        var name = string.IsNullOrWhiteSpace(import.Name) ? SuggestName(file) : import.Name.Trim().ToLowerInvariant();
        if (!NameRegex().IsMatch(name)) throw ApiException.Validation(new Dictionary<string, string[]> { ["name"] = ["نام فقط حروف کوچک لاتین، عدد، نقطه، - و _ (تا ۸۰ نویسه)."] });
        var baseName = name;
        for (var i = 2; _manifest.Models.Any(m => m.Name == name); i++) name = $"{baseName}-{i}";
        var entry = new ModelEntry
        {
            Name = name,
            Title = string.IsNullOrWhiteSpace(import.Title) ? null : import.Title.Trim(),
            File = file,
            Role = role,
            Ctx = import.Ctx is > 0 ? import.Ctx : null,
            Sha256 = sha256,
            Size = FileSize(Path.Combine(Dir, file)),
            Licence = string.IsNullOrWhiteSpace(import.Licence) ? null : import.Licence.Trim(),
            Tier = ModelTiers.All.Contains(import.Tier) ? import.Tier : null,
            Args = import.Args is { Count: > 0 } a ? a : null,
            Source = source,
            AddedAt = DateTime.UtcNow,
            VerifiedAt = sha256 is null ? null : DateTime.UtcNow,
        };
        Apply(entry, info);
        entry.Tier ??= ModelTiers.FromSize(entry.SizeBytes, role);
        var activate = import.Activate ?? !_manifest.Models.Any(m => m.Role == role && m.Active);
        if (activate) foreach (var m in _manifest.Models.Where(m => m.Role == role)) m.Active = false;
        entry.Active = activate;
        _manifest.Models.Add(entry);
        RefreshStatus();
        return Clone(entry);
    }

    public Task<ModelEntry> Activate(string name, CancellationToken ct = default) => Change(() =>
    {
        var m = Find(name);
        if (!Usable(m)) throw ApiException.BadRequest(m.Error ?? "این مدل قابل استفاده نیست.");
        foreach (var o in _manifest.Models.Where(o => o.Role == m.Role)) o.Active = false;
        m.Active = true;
        return Clone(m);
    }, ct);

    public Task<ModelEntry> Update(string name, ModelImport patch, CancellationToken ct = default) => Change(() =>
    {
        var m = Find(name);
        if (patch.Role is { } role && role != m.Role)
        {
            if (!ModelRoles.Valid(role)) throw ApiException.Validation(new Dictionary<string, string[]> { ["role"] = ["نقش نامعتبر است."] });
            m.Role = role;
            m.Active = false;
        }
        if (patch.Title is not null) m.Title = patch.Title.Trim().Length == 0 ? null : patch.Title.Trim();
        if (patch.Licence is not null) m.Licence = patch.Licence.Trim().Length == 0 ? null : patch.Licence.Trim();
        if (patch.Tier is not null) m.Tier = ModelTiers.All.Contains(patch.Tier) ? patch.Tier : m.Tier;
        if (patch.Ctx is not null) m.Ctx = patch.Ctx > 0 ? patch.Ctx : null;
        if (patch.Args is not null)
        {
            LlamaServerArgs.Validate(patch.Args, "args");
            m.Args = patch.Args.Count > 0 ? patch.Args : null;
        }
        return Clone(m);
    }, ct);

    public Task<ModelEntry> Remove(string name, bool deleteFile, CancellationToken ct = default) => Change(() =>
    {
        var m = Find(name);
        // the files first: one that cannot be deleted leaves the model listed, and the delete can be tried again
        if (deleteFile) DeleteFiles(PathOf(m));
        _manifest.Models.Remove(m);
        return m;
    }, ct);

    /// <summary>Deletes a model file and the other shards of a split model.</summary>
    private static void DeleteFiles(string path)
    {
        try
        {
            var files = new List<string>();
            if (System.IO.File.Exists(path)) files.Add(path);
            var shard = ShardRegex().Match(Path.GetFileName(path));
            if (shard.Success)
                files.AddRange(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path)[..shard.Index] + "-*-of-" + shard.Groups[2].Value + ".gguf")
                    .Where(f => !string.Equals(Path.GetFullPath(f), path, StringComparison.OrdinalIgnoreCase)));
            foreach (var file in files)
            {
                // copied from read-only media a model keeps the read-only attribute, which stops a delete on Windows
                var attributes = System.IO.File.GetAttributes(file);
                if (attributes.HasFlag(FileAttributes.ReadOnly)) System.IO.File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                System.IO.File.Delete(file);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw ApiException.Conflict("فایل مدل پاک نشد: در حال استفاده است (مثلاً محاسبهٔ SHA-256 یا موتور) یا اجازهٔ پاک کردن آن نیست؛ کمی بعد دوباره تلاش کنید. (" + e.Message + ")");
        }
    }

    /// <summary>Registers every unlisted GGUF file in the folder (roles guessed; hashed in the background).</summary>
    public async Task<int> RegisterUnlisted(CancellationToken ct = default)
    {
        var files = UnlistedFiles().Where(f => f.Gguf).ToList();
        foreach (var f in files)
        {
            try { await RegisterExisting(f.File, new ModelImport(null, null, f.SuggestedRole, null, null, null, null, null), "folder", ct); }
            catch (ApiException e) { _log?.LogWarning("model file {File} not registered: {Error}", f.File, e.Message); }
        }
        return files.Count;
    }

    // ------------------------------------------------------------------------------------------------ hashing

    /// <summary>Recomputes the SHA-256: a listed hash that differs marks the model corrupt (not started).</summary>
    public async Task<ModelEntry> Verify(string name, CancellationToken ct = default)
    {
        ModelEntry m;
        await _lock.WaitAsync(ct);
        try { LoadIfChanged(); m = Clone(Find(name)); }
        finally { _lock.Release(); }
        var path = PathOf(m);
        if (!System.IO.File.Exists(path)) throw ApiException.NotFound("فایل مدل در پوشهٔ مدل‌ها نیست.");
        var sha = await Hash(path, ct);
        return await Change(() =>
        {
            var e = Find(name);
            if (e.Sha256 is { Length: > 0 } listed && !listed.Equals(sha, StringComparison.OrdinalIgnoreCase))
            {
                e.Status = "corrupt";
                e.Error = "SHA-256 فایل با فهرست مدل‌ها نمی‌خواند؛ فایل ناقص یا دست‌کاری شده است.";
            }
            else
            {
                e.Sha256 = sha;
                e.Status = "ok";
                e.Error = null;
            }
            e.VerifiedAt = DateTime.UtcNow;
            return Clone(e);
        }, ct);
    }

    private void StartHashing(string file)
    {
        lock (_hashing) if (!_hashing.Add(file)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var entry = (await List()).FirstOrDefault(m => Same(m.File, file));
                if (entry is null || entry.Sha256 is not null) return;
                var sha = await Hash(PathOf(entry));
                await Change(() =>
                {
                    var e = _manifest.Models.FirstOrDefault(m => Same(m.File, file));
                    if (e is not null && e.Sha256 is null)
                    {
                        e.Sha256 = sha;
                        e.VerifiedAt = DateTime.UtcNow;
                        e.Status = "ok";
                    }
                    return true;
                }, CancellationToken.None);
            }
            catch (Exception e) { _log?.LogWarning(e, "hashing model {File} failed", file); }
            finally { lock (_hashing) _hashing.Remove(file); }
        });
    }

    /// <summary>Hashes listed models that have no hash yet (after start-up).</summary>
    public void HashPending()
    {
        _lock.Wait();
        List<string> files;
        try
        {
            LoadIfChanged();
            files = _manifest.Models.Where(m => m.Sha256 is null && System.IO.File.Exists(PathOf(m))).Select(m => m.File).ToList();
        }
        finally { _lock.Release(); }
        foreach (var f in files) StartHashing(f);
    }

    public static async Task<string> Hash(string path, CancellationToken ct = default)
    {
        await using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan | FileOptions.Asynchronous);
        return Convert.ToHexString(await SHA256.HashDataAsync(f, ct)).ToLowerInvariant();
    }

    private static async Task<string> CopyHashing(Stream src, string target, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var dst = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
        var buffer = new byte[1 << 20];
        int n;
        while ((n = await src.ReadAsync(buffer, ct)) > 0)
        {
            hash.AppendData(buffer, 0, n);
            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static ModelEntry Clone(ModelEntry m) => JsonSerializer.Deserialize<ModelEntry>(JsonSerializer.Serialize(m, FileJson), FileJson)!;
}

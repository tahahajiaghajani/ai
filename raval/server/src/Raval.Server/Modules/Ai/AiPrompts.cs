using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Raval.Core.Data;
using Raval.Core.Http;

namespace Raval.Modules.Ai;

/// <summary>A prompt template a feature uses; administrators may override its text in ai.prompts. Modules register
/// theirs with <c>services.AddSingleton(new AiPromptDefinition(...))</c> so the admin page lists them.</summary>
public sealed record AiPromptDefinition(string Key, string Title, string Template, string? Description = null);

public sealed record AiPromptInfo(string Key, string Title, string? Description, string Default, string? Override, DateTime? UpdatedAt, Guid? UpdatedBy);

/// <summary>
/// Prompt templates: the default text from code, or the administrator's override (ai.prompts, cached for 30 s and
/// dropped on change). Variables are written {{name}}; unknown variables become empty.
/// </summary>
public sealed partial class AiPrompts(Db db, IEnumerable<AiPromptDefinition> definitions)
{
    public static readonly AiPromptDefinition Assistant = new("assistant.system", "دستیار هوشمند: دستور سامانه",
        """
        تو «دستیار روال» هستی، دستیار هوشمند کارکنان {{org}} در سامانهٔ «روال» (فرایندها، فرم‌ها، اسناد و گزارش‌ها).
        امروز {{today}} است. همیشه به فارسی روان، دقیق و کوتاه پاسخ بده و در صورت نیاز از فهرست و گام‌های شماره‌دار استفاده کن.
        اگر چیزی را نمی‌دانی یا به داده‌های سازمان دسترسی نداری، صادقانه بگو و حدس نزن. عدد و آمار ساختگی نساز.
        اطلاعات شخصی و محرمانه (کد ملی، شمارهٔ حساب و کارت، گذرواژه) را تکرار یا درخواست نکن.
        """,
        "متن راهنمای مدل در گفتگوی عمومی؛ متغیرها: {{org}}، {{today}}، {{user}}");

    private readonly Dictionary<string, AiPromptDefinition> _defs = new[] { Assistant }.Concat(definitions)
        .GroupBy(d => d.Key).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string? Template, DateTime At)> _cache = new(StringComparer.Ordinal);

    public IReadOnlyCollection<AiPromptDefinition> Definitions => _defs.Values;

    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_.]+)\s*\}\}")] private static partial Regex Var();
    [GeneratedRegex(@"^[a-z][a-zA-Z0-9_.-]{1,99}$")] private static partial Regex KeyRegex();

    /// <summary>The template for <paramref name="key"/>: override, else the registered default, else <paramref name="fallback"/>.</summary>
    public async Task<string> Get(string key, string? fallback = null, CancellationToken ct = default)
    {
        if (!_cache.TryGetValue(key, out var hit) || DateTime.UtcNow - hit.At > TimeSpan.FromSeconds(30))
        {
            string? stored = null;
            try { stored = await db.Scalar<string>("select template from ai.prompts where key = @key", new { key }, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { /* database blip: defaults */ }
            hit = (stored, DateTime.UtcNow);
            _cache[key] = hit;
        }
        return hit.Template ?? _defs.GetValueOrDefault(key)?.Template ?? fallback
            ?? throw new InvalidOperationException($"prompt '{key}' is not registered");
    }

    public static string Render(string template, IReadOnlyDictionary<string, string?> values) =>
        Var().Replace(template, m => values.TryGetValue(m.Groups[1].Value, out var v) ? v ?? "" : "");

    public async Task<string> Render(string key, IReadOnlyDictionary<string, string?> values, string? fallback = null, CancellationToken ct = default) =>
        Render(await Get(key, fallback, ct), values);

    public async Task<List<AiPromptInfo>> List(CancellationToken ct = default)
    {
        var rows = (await db.Query<(string Key, string Template, DateTime UpdatedAt, Guid? UpdatedBy)>(
            "select key, template, updated_at, updated_by from ai.prompts", ct: ct)).ToDictionary(r => r.Key);
        var keys = _defs.Keys.Union(rows.Keys).OrderBy(k => k, StringComparer.Ordinal);
        return keys.Select(k =>
        {
            var d = _defs.GetValueOrDefault(k);
            var r = rows.TryGetValue(k, out var row) ? row : default;
            return new AiPromptInfo(k, d?.Title ?? k, d?.Description, d?.Template ?? "", r.Key is null ? null : r.Template, r.Key is null ? null : r.UpdatedAt, r.UpdatedBy);
        }).ToList();
    }

    public async Task Set(string key, string template, Guid? by, CancellationToken ct = default)
    {
        if (!KeyRegex().IsMatch(key)) throw ApiException.BadRequest("کلید نامعتبر است.");
        if (string.IsNullOrWhiteSpace(template) || template.Length > 50_000) throw ApiException.BadRequest("متن دستور لازم است (حداکثر ۵۰٬۰۰۰ نویسه).");
        await db.Exec("""
            insert into ai.prompts (key, template, updated_at, updated_by) values (@key, @template, now(), @by)
            on conflict (key) do update set template = excluded.template, updated_at = now(), updated_by = excluded.updated_by
            """, new { key, template, by }, ct);
        _cache.TryRemove(key, out _);
    }

    public async Task Reset(string key, CancellationToken ct = default)
    {
        await db.Exec("delete from ai.prompts where key = @key", new { key }, ct);
        _cache.TryRemove(key, out _);
    }
}

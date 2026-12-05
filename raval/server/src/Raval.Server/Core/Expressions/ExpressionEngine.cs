using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jint;
using Jint.Native;
using Jint.Runtime;
using Raval.Core.Http;
using Raval.Core.Persian;

namespace Raval.Core.Expressions;

/// <summary>
/// Sandboxed JavaScript for form calculations, validation rules, gateway conditions and script tasks (Jint: no
/// CLR access, no I/O; limits on time, statements, memory and recursion). The web app evaluates form expressions
/// with its own safe evaluator (web/src/lib/expr.ts) using the same helper names, so a form behaves the same in
/// the browser and on the server, which always re-checks.
/// Helpers: sum avg min max count sumOf avgOf minOf maxOf round abs len upper lower trim contains startsWith isEmpty coalesce iif
/// today now addDays diffDays jalali toNumber toText faDigits enDigits
/// validNationalCode validLegalId validSheba validCard validMobile validPostalCode.
/// </summary>
public sealed class ExpressionEngine
{
    private readonly ConcurrentDictionary<string, Prepared<Acornima.Ast.Script>> _cache = new();

    public sealed record Limits(TimeSpan Timeout, int MaxStatements, long MemoryBytes)
    {
        public static readonly Limits Expression = new(TimeSpan.FromMilliseconds(250), 20_000, 8 * 1024 * 1024);
        public static readonly Limits Script = new(TimeSpan.FromSeconds(5), 2_000_000, 64 * 1024 * 1024);
    }

    /// <summary>Evaluates an expression with the given variables; returns its value as JSON (null for undefined).</summary>
    public JsonNode? Evaluate(string expression, IReadOnlyDictionary<string, JsonNode?> variables, Limits? limits = null)
    {
        if (string.IsNullOrWhiteSpace(expression)) return null;
        var engine = NewEngine(limits ?? Limits.Expression);
        foreach (var (k, v) in variables) SetJson(engine, k, v);
        try
        {
            var prepared = _cache.GetOrAdd("(" + expression + "\n)", src => Engine.PrepareScript(src, options: new ScriptPreparationOptions { ParsingOptions = new ScriptParsingOptions { Tolerant = false } }));
            var result = engine.Evaluate(prepared);
            return ToJson(engine, result);
        }
        catch (Exception e) when (e is JavaScriptException or ExecutionCanceledException or TimeoutException or StatementsCountOverflowException or MemoryLimitExceededException or RecursionDepthOverflowException or Acornima.ParseErrorException)
        {
            throw new ExpressionException(Describe(e), e);
        }
    }

    public bool EvaluateBool(string expression, IReadOnlyDictionary<string, JsonNode?> variables, Limits? limits = null)
    {
        var v = Evaluate(expression, variables, limits);
        return v switch
        {
            null => false,
            JsonValue j when j.TryGetValue<bool>(out var b) => b,
            JsonValue j when j.TryGetValue<double>(out var d) => d != 0,
            JsonValue j when j.TryGetValue<string>(out var s) => s.Length > 0,
            _ => true,
        };
    }

    /// <summary>Runs a script task body. It reads <c>vars</c> (the process variables) and may return an object whose
    /// properties become variables, or assign <c>vars.x = ...</c>.</summary>
    public JsonObject RunScript(string script, JsonObject vars, IReadOnlyDictionary<string, JsonNode?>? extra = null)
    {
        var engine = NewEngine(Limits.Script);
        SetJson(engine, "vars", vars.DeepClone());
        if (extra is not null) foreach (var (k, v) in extra) SetJson(engine, k, v);
        try
        {
            var result = engine.Evaluate("(function(){\n" + script + "\n})()");
            var updated = ToJson(engine, engine.GetValue("vars")) as JsonObject ?? new JsonObject();
            if (ToJson(engine, result) is JsonObject ret)
                foreach (var (k, v) in ret) updated[k] = v?.DeepClone();
            return updated;
        }
        catch (Exception e) when (e is JavaScriptException or ExecutionCanceledException or TimeoutException or StatementsCountOverflowException or MemoryLimitExceededException or RecursionDepthOverflowException or Acornima.ParseErrorException)
        {
            throw new ExpressionException(Describe(e), e);
        }
    }

    /// <summary>Checks syntax only (designer validation): null, or a Persian message pointing into the person's own text.</summary>
    public string? SyntaxError(string expression) => Prepare("(", expression, "\n)");

    /// <summary>Checks a script task body the way <see cref="RunScript"/> runs it.</summary>
    public string? ScriptSyntaxError(string script) => Prepare("(function(){\n", script, "\n})");

    private string? Prepare(string prefix, string code, string suffix)
    {
        try { Engine.PrepareScript(prefix + code + suffix); return null; }
        catch (Exception e)
        {
            if ((e as Acornima.ParseErrorException ?? e.InnerException as Acornima.ParseErrorException) is not { } p) return "خطای نگارشی در عبارت.";
            // positions of the wrapper are taken out: the line and column in what the person wrote, or "it ends too early"
            var line = p.LineNumber - prefix.Count(c => c == '\n');
            var lines = code.Split('\n').Length;
            if (line < 1 || line > lines) return "خطای نگارشی: عبارت ناتمام است.";
            var column = (line == 1 ? p.Column - (prefix.Length - prefix.LastIndexOf('\n') - 1) : p.Column) + 1;
            var where = lines > 1 ? $"سطر {Raval.Core.Persian.PersianText.ToPersianDigits(line.ToString())}، ستون " : "ستون ";
            return $"خطای نگارشی در {where}{Raval.Core.Persian.PersianText.ToPersianDigits(Math.Max(1, column).ToString())}: {SyntaxText(p.Description)}";
        }
    }

    private static string SyntaxText(string? description)
    {
        var d = (description ?? "").Trim().TrimEnd('.');
        if (d.StartsWith("Unexpected token", StringComparison.Ordinal)) return $"نویسهٔ نابه‌جای «{d["Unexpected token".Length..].Trim().Trim('\'', '"')}»";
        return d switch
        {
            "Unexpected end of input" => "عبارت ناتمام است",
            "Invalid or unexpected token" => "نویسهٔ نامعتبر",
            "Unexpected number" => "عدد نابه‌جا",
            "Unexpected string" => "متن نابه‌جا",
            _ when d.StartsWith("Unexpected identifier", StringComparison.Ordinal) => "نام نابه‌جا" + (d.Length > "Unexpected identifier".Length ? " " + d["Unexpected identifier".Length..].Trim() : ""),
            _ when d.StartsWith("Unterminated string", StringComparison.Ordinal) => "متنی که بسته نشده است",
            _ => d,
        };
    }

    private static string Describe(Exception e) => e switch
    {
        TimeoutException or ExecutionCanceledException => "اجرای عبارت بیش از حد طول کشید.",
        StatementsCountOverflowException => "اجرای عبارت بیش از حد طولانی است.",
        MemoryLimitExceededException => "عبارت حافظهٔ زیادی مصرف کرد.",
        RecursionDepthOverflowException => "عبارت بیش از حد بازگشتی است.",
        Acornima.ParseErrorException p => "خطای نگارشی در عبارت: " + p.Description,
        JavaScriptException j => "خطا در عبارت: " + j.Message,
        _ => e.Message,
    };

    private static Engine NewEngine(Limits l)
    {
        var engine = new Engine(o => o
            .Strict()
            .TimeoutInterval(l.Timeout)
            .MaxStatements(l.MaxStatements)
            .LimitMemory(l.MemoryBytes)
            .LimitRecursion(64)
            .Culture(CultureInfo.InvariantCulture)
            .LocalTimeZone(Jalali.Tehran));
        Helpers(engine);
        return engine;
    }

    // An argument a call leaves out reaches a helper as null (Jint), where the browser's helper gets undefined.
    private static bool Missing(JsValue? v) => v is null || v.IsUndefined() || v.IsNull();

    /// <summary>JavaScript's String(v) (a list is its items joined with commas; Jint's own ToString() writes "(2)[]").</summary>
    private static string JsString(JsValue? v) => TypeConverter.ToString(v ?? JsValue.Undefined);

    /// <summary>A value as the browser's helpers read text, String(v ?? "") (web/src/lib/expr.ts): null and undefined — an
    /// empty field that is not text-like, a member of a missing object — are no text, not the words "null" and "undefined".</summary>
    private static string Text(JsValue? v) => Missing(v) ? "" : JsString(v);

    private static void Helpers(Engine e)
    {
        static double Num(JsValue? v) => v is null ? 0 : v.IsNumber() ? v.AsNumber()
            : v.IsString() && double.TryParse(PersianText.ToLatinDigits(v.AsString()).Replace(",", "").Replace("٬", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d
            : v.IsBoolean() ? (v.AsBoolean() ? 1 : 0) : 0;
        static IEnumerable<JsValue> Items(JsValue[] args) => args.Length == 1 && args[0] is { } a && a.IsArray() ? a.AsArray() : args.Where(x => x is not null);

        e.SetValue("sum", new Func<JsValue[], double>(a => Items(a).Sum(Num)));
        e.SetValue("avg", new Func<JsValue[], double>(a => Items(a).Select(Num).DefaultIfEmpty(0).Average()));
        e.SetValue("min", new Func<JsValue[], double>(a => Items(a).Select(Num).DefaultIfEmpty(0).Min()));
        e.SetValue("max", new Func<JsValue[], double>(a => Items(a).Select(Num).DefaultIfEmpty(0).Max()));
        e.SetValue("count", new Func<JsValue[], double>(a => Items(a).Count(x => !x.IsNull() && !x.IsUndefined() && !(x.IsString() && x.AsString() == ""))));
        // grid columns: sumOf(items, 'amount') over an array of row objects
        static IEnumerable<double> Column(JsValue? rows, JsValue? key)
        {
            if (rows is null || !rows.IsArray() || key is null) yield break;
            var k = key.ToString();
            foreach (var r in rows.AsArray())
                if (r is not null && r.IsObject()) yield return Num(r.AsObject().Get(k));
        }
        e.SetValue("sumOf", new Func<JsValue, JsValue, double>((rows, key) => Column(rows, key).Sum()));
        e.SetValue("avgOf", new Func<JsValue, JsValue, double>((rows, key) => Column(rows, key).DefaultIfEmpty(0).Average()));
        e.SetValue("minOf", new Func<JsValue, JsValue, double>((rows, key) => Column(rows, key).DefaultIfEmpty(0).Min()));
        e.SetValue("maxOf", new Func<JsValue, JsValue, double>((rows, key) => Column(rows, key).DefaultIfEmpty(0).Max()));
        e.SetValue("round", new Func<JsValue, JsValue, double>((v, d) => Math.Round(Num(v), Missing(d) ? 0 : (int)Num(d), MidpointRounding.AwayFromZero)));
        e.SetValue("abs", new Func<JsValue, double>(v => Math.Abs(Num(v))));
        e.SetValue("toNumber", new Func<JsValue, double>(Num));
        e.SetValue("toText", new Func<JsValue, string>(Text));
        e.SetValue("len", new Func<JsValue, double>(v => Missing(v) ? 0 : v.IsArray() ? v.AsArray().Length : v.IsString() ? v.AsString().Length : 0));
        e.SetValue("upper", new Func<JsValue, string>(v => Text(v).ToUpperInvariant()));
        e.SetValue("lower", new Func<JsValue, string>(v => Text(v).ToLowerInvariant()));
        e.SetValue("trim", new Func<JsValue, string>(v => Text(v).Trim()));
        // a list holds the value when String(item) is String(value), as the browser's h.map(String).includes(String(n))
        e.SetValue("contains", new Func<JsValue, JsValue, bool>((h, n) => !Missing(h) && h.IsArray()
            ? h.AsArray().Any(x => JsString(x) == JsString(n))
            : PersianText.Normalize(Text(h)).Contains(PersianText.Normalize(Text(n)), StringComparison.Ordinal)));
        e.SetValue("startsWith", new Func<JsValue, JsValue, bool>((h, n) => PersianText.Normalize(Text(h)).StartsWith(PersianText.Normalize(Text(n)), StringComparison.Ordinal)));
        e.SetValue("isEmpty", new Func<JsValue, bool>(v => Missing(v) || (v.IsString() && v.AsString().Trim() == "") || (v.IsArray() && v.AsArray().Length == 0)));
        e.SetValue("coalesce", new Func<JsValue[], JsValue>(a => a.FirstOrDefault(x => !x.IsNull() && !x.IsUndefined() && !(x.IsString() && x.AsString() == "")) ?? JsValue.Null));
        e.SetValue("iif", new Func<JsValue, JsValue, JsValue, JsValue>((c, a, b) => !Missing(c) && TypeConverter.ToBoolean(c) ? a ?? JsValue.Undefined : b ?? JsValue.Undefined));
        e.SetValue("today", new Func<string>(() => Jalali.ToTehran(DateTime.UtcNow).ToString("yyyy-MM-dd")));
        e.SetValue("now", new Func<string>(() => DateTime.UtcNow.ToString("O")));
        e.SetValue("addDays", new Func<JsValue, JsValue, string>((d, n) =>
            ParseDate(d) is { } dt ? dt.AddDays(Num(n)).ToString(Text(d).Length <= 10 ? "yyyy-MM-dd" : "O") : ""));
        e.SetValue("diffDays", new Func<JsValue, JsValue, double>((a, b) =>
            ParseDate(a) is { } x && ParseDate(b) is { } y ? Math.Round((x - y).TotalDays, 2) : 0));
        e.SetValue("jalali", new Func<JsValue, string>(d => ParseDate(d) is { } dt ? Jalali.Format(dt.Kind == DateTimeKind.Utc ? dt : Jalali.FromTehran(dt)) : ""));
        e.SetValue("faDigits", new Func<JsValue, string>(v => PersianText.ToPersianDigits(Text(v))));
        e.SetValue("enDigits", new Func<JsValue, string>(v => PersianText.ToLatinDigits(Text(v))));
        e.SetValue("validNationalCode", new Func<JsValue, bool>(v => IranValidators.NationalCode(Text(v))));
        e.SetValue("validLegalId", new Func<JsValue, bool>(v => IranValidators.LegalNationalId(Text(v))));
        e.SetValue("validSheba", new Func<JsValue, bool>(v => IranValidators.Sheba(Text(v))));
        e.SetValue("validCard", new Func<JsValue, bool>(v => IranValidators.CardNumber(Text(v))));
        e.SetValue("validMobile", new Func<JsValue, bool>(v => IranValidators.Mobile(Text(v))));
        e.SetValue("validPostalCode", new Func<JsValue, bool>(v => IranValidators.PostalCode(Text(v))));
    }

    private static DateTime? ParseDate(JsValue v)
    {
        var s = Text(v);
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d))
            return s.Length <= 10 ? DateTime.SpecifyKind(d.Date, DateTimeKind.Unspecified) : d;
        return Jalali.TryParse(s, out var j) ? j : null;
    }

    private static void SetJson(Engine engine, string name, JsonNode? value)
    {
        if (value is null) { engine.SetValue(name, JsValue.Null); return; }
        var parsed = engine.Evaluate("(" + value.ToJsonString() + ")");
        engine.SetValue(name, parsed);
    }

    private static JsonNode? ToJson(Engine engine, JsValue v)
    {
        if (v.IsUndefined() || v.IsNull()) return null;
        if (v.IsBoolean()) return JsonValue.Create(v.AsBoolean());
        if (v.IsNumber())
        {
            var d = v.AsNumber();
            if (double.IsNaN(d) || double.IsInfinity(d)) return null;
            return d == Math.Floor(d) && Math.Abs(d) < 9e15 ? JsonValue.Create((long)d) : JsonValue.Create(d);
        }
        if (v.IsString()) return JsonValue.Create(v.AsString());
        var json = new Jint.Native.Json.JsonSerializer(engine).Serialize(v, JsValue.Undefined, JsValue.Undefined);
        return json.IsString() ? JsonNode.Parse(json.AsString()) : null;
    }
}

public sealed class ExpressionException(string message, Exception? inner = null) : ApiException(422, "expression", message)
{
    public Exception? Original { get; } = inner;
}

public static class JsonVars
{
    public static Dictionary<string, JsonNode?> From(JsonObject? obj, params (string Key, JsonNode? Value)[] extra)
    {
        var d = new Dictionary<string, JsonNode?>();
        if (obj is not null) foreach (var (k, v) in obj) if (IsIdentifier(k)) d[k] = v;
        foreach (var (k, v) in extra) d[k] = v;
        return d;
    }

    public static bool IsIdentifier(string s) =>
        s.Length > 0 && (char.IsLetter(s[0]) || s[0] == '_' || s[0] == '$') && s.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '$');

    public static JsonNode? Node<T>(T value) => JsonSerializer.SerializeToNode(value, Json.Options);
}

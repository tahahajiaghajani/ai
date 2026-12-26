using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Acornima;
using Acornima.Ast;
using Raval.Core.Expressions;

namespace Raval.Modules.Forms.Validation;

/// <summary>
/// Form expressions on the server through the core <see cref="ExpressionEngine"/>, kept equal to the browser's
/// interpreter (web/src/lib/expr.ts): only the identifiers an expression uses are passed in (prepared the same way
/// as the web's <c>exprScope</c>), member access is null-safe like the web's (<c>a.b</c> on a missing object reads
/// as undefined), errors fall back to the same defaults, and <see cref="Check"/> accepts only the JavaScript subset
/// the web interpreter understands (designer and publish lint).
/// </summary>
public sealed class ExprRunner(ExpressionEngine engine)
{
    /// <summary>Helper functions of both evaluators (ExpressionEngine ↔ web HELPERS).</summary>
    public static readonly HashSet<string> Helpers =
    [
        "sum", "avg", "min", "max", "count", "sumOf", "avgOf", "minOf", "maxOf", "round", "abs", "toNumber", "toText", "len", "upper", "lower", "trim", "contains",
        "startsWith", "isEmpty", "coalesce", "iif", "today", "now", "addDays", "diffDays", "jalali", "faDigits", "enDigits",
        "validNationalCode", "validLegalId", "validSheba", "validCard", "validMobile", "validPostalCode", "lookupValue",
    ];

    /// <summary>Helpers that read the person and the day an expression runs for (<see cref="ExprContext"/>), and age(). They
    /// came after field keys did, so a field may bear their name: then the name alone is that field's value and a call is
    /// still the helper, in both evaluators (here the variable is renamed: <see cref="Names"/>).</summary>
    public static readonly HashSet<string> ContextHelpers = ["currentUser", "currentUnit", "hasRole", "age"];

    /// <summary>The helper a call names — its own name or a Persian one (<see cref="ExprAliases"/>) — or null.</summary>
    public static string? HelperName(string name) =>
        Helpers.Contains(name) || ContextHelpers.Contains(name) ? name : ExprAliases.Of(name);

    /// <summary>Names a field key may not use (helpers, expression variables, JavaScript words).</summary>
    public static readonly HashSet<string> Reserved =
    [
        .. Helpers, "value", "row", "data", "undefined", "null", "true", "false", "NaN", "Infinity", "this", "new", "var", "let", "const",
        "function", "return", "if", "else", "for", "while", "do", "switch", "case", "break", "continue", "default", "delete", "typeof",
        "instanceof", "in", "of", "void", "with", "yield", "await", "async", "class", "extends", "super", "import", "export", "try",
        "catch", "finally", "throw", "debugger", "enum", "static", "implements", "interface", "package", "private", "protected", "public",
        "arguments", "eval", "Math", "Date", "JSON", "Object", "Array", "String", "Number", "Boolean", "RegExp", "Error", "Symbol",
        "Promise", "Map", "Set", "globalThis", "constructor", "prototype", "__proto__",
    ];

    /// <param name="Calls">the helpers it calls, by their own names</param>
    /// <param name="Renamed">variables named like a context helper and the name the runnable text gives them</param>
    public sealed record Compiled(string Source, string Runnable, IReadOnlySet<string> Identifiers, string? SyntaxError, string? SubsetError,
        IReadOnlySet<string> Calls, IReadOnlyDictionary<string, string> Renamed);

    private static readonly IReadOnlySet<string> NoNames = new HashSet<string>();
    private static readonly IReadOnlyDictionary<string, string> NoRenames = new Dictionary<string, string>();

    private static readonly ConcurrentDictionary<string, Compiled> Cache = new();

    public static Compiled Compile(string source)
    {
        if (Cache.TryGetValue(source, out var hit)) return hit;
        Compiled result;
        try
        {
            var expr = new Parser().ParseExpression(source);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var edits = new List<(int Pos, int Len, string Text)>();
            var subset = Walk(expr, source, ids, edits);
            var calls = new HashSet<string>(StringComparer.Ordinal);
            var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
            Names(expr, calls, renamed, edits);
            var runnable = source;
            if (edits.Count > 0)
            {
                var sb = new StringBuilder(source);
                foreach (var (pos, len, text) in edits.OrderByDescending(e => e.Pos)) sb.Remove(pos, len).Insert(pos, text);
                runnable = sb.ToString();
                try { new Parser().ParseExpression(runnable); } catch (ParseErrorException) { runnable = source; }
            }
            result = new Compiled(source, runnable, ids, null, subset, calls, renamed);
        }
        catch (ParseErrorException e)
        {
            result = new Compiled(source, source, new HashSet<string>(), "خطای نگارشی: " + e.Description, null, NoNames, NoRenames);
        }
        if (Cache.Count > 5000) Cache.Clear();
        Cache[source] = result;
        return result;
    }

    /// <summary>Design-time check: null when the expression is valid for both evaluators, otherwise a Persian message.</summary>
    public static string? Check(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        var c = Compile(source);
        return c.SyntaxError ?? c.SubsetError;
    }

    /// <summary>Collects variable names and null-safe member edits; returns the first construct outside the web subset.</summary>
    private static string? Walk(Node n, string src, HashSet<string> ids, List<(int, int, string)> edits)
    {
        switch (n)
        {
            case Literal lit:
                return lit.Value is System.Text.RegularExpressions.Regex || lit.Raw.StartsWith('/') ? "عبارت منظم (regex) در عبارت پشتیبانی نمی‌شود." : null;
            case Identifier id:
                ids.Add(id.Name);
                return null;
            case ArrayExpression arr:
            {
                string? err = null;
                foreach (var el in arr.Elements)
                {
                    if (el is null) continue;
                    if (el is SpreadElement) return "عملگر ... پشتیبانی نمی‌شود.";
                    err ??= Walk(el, src, ids, edits);
                }
                return err;
            }
            case MemberExpression m:
            {
                var err = Walk(m.Object, src, ids, edits);
                if (m.Computed) err ??= Walk(m.Property, src, ids, edits);
                if (!m.Optional)
                {
                    if (m.Computed)
                    {
                        var at = src.LastIndexOf('[', Math.Max(m.Property.Start - 1, 0));
                        if (at >= m.Object.End) edits.Add((at, 1, "?.["));
                    }
                    else
                    {
                        var at = src.LastIndexOf('.', Math.Max(m.Property.Start - 1, 0));
                        if (at >= m.Object.End) edits.Add((at, 1, "?."));
                    }
                }
                return err;
            }
            case UnaryExpression u:
                return u.Operator is Operator.LogicalNot or Operator.UnaryNegation or Operator.UnaryPlus
                    ? Walk(u.Argument, src, ids, edits)
                    : $"عملگر «{OperatorText(u.Operator)}» پشتیبانی نمی‌شود.";
            case BinaryExpression b:
            {
                if (!AllowedBinary.Contains(b.Operator)) return $"عملگر «{OperatorText(b.Operator)}» پشتیبانی نمی‌شود.";
                return Walk(b.Left, src, ids, edits) ?? Walk(b.Right, src, ids, edits);
            }
            case ConditionalExpression c:
                return Walk(c.Test, src, ids, edits) ?? Walk(c.Consequent, src, ids, edits) ?? Walk(c.Alternate, src, ids, edits);
            case CallExpression call:
            {
                if (call.Callee is not Identifier fn) return "فقط تابع‌های تعریف‌شده (مثل sum یا round) را می‌توان صدا زد.";
                if (HelperName(fn.Name) is null) return $"تابع «{fn.Name}» شناخته نیست.";
                string? err = null;
                foreach (var a in call.Arguments)
                {
                    if (a is SpreadElement) return "عملگر ... پشتیبانی نمی‌شود.";
                    err ??= Walk(a, src, ids, edits);
                }
                return err;
            }
            case ChainExpression chain:
                return Walk(chain.Expression, src, ids, edits);
            case ParenthesizedExpression p:
                return Walk(p.Expression, src, ids, edits);
            case ArrowFunctionExpression or FunctionExpression:
                return "تعریف تابع در عبارت پشتیبانی نمی‌شود.";
            case TemplateLiteral or TaggedTemplateExpression:
                return "رشتهٔ قالبی (`...`) پشتیبانی نمی‌شود؛ از + استفاده کنید.";
            case ObjectExpression:
                return "شیء {...} در عبارت پشتیبانی نمی‌شود.";
            case AssignmentExpression or UpdateExpression:
                return "مقداردهی در عبارت مجاز نیست.";
            case SequenceExpression:
                return "فقط یک عبارت مجاز است.";
            default:
                return $"ساختار «{n.Type}» در عبارت پشتیبانی نمی‌شود.";
        }
    }

    /// <summary>
    /// The helpers an expression calls, each by its own name (a call by a Persian name is rewritten to it), and its variables
    /// named like a context helper — <c>age</c>, a field, beside <c>age(birthDate)</c> — renamed (<c>__age</c>), so the
    /// field's value does not hide the helper: in the browser a call never reads a variable.
    /// </summary>
    private static void Names(Node expr, HashSet<string> calls, Dictionary<string, string> renamed, List<(int, int, string)> edits)
    {
        var nodes = expr.DescendantNodesAndSelf().ToList();
        var callees = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        var properties = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        foreach (var n in nodes)
        {
            if (n is CallExpression { Callee: Identifier fn })
            {
                callees.Add(fn);
                if (HelperName(fn.Name) is not { } name) continue;
                calls.Add(name);
                if (name != fn.Name) edits.Add((fn.Start, fn.End - fn.Start, name));
            }
            else if (n is MemberExpression { Computed: false } m) properties.Add(m.Property);
        }
        foreach (var n in nodes)
            if (n is Identifier id && ContextHelpers.Contains(id.Name) && !callees.Contains(id) && !properties.Contains(id))
            {
                renamed[id.Name] = "__" + id.Name;
                edits.Add((id.Start, id.End - id.Start, "__" + id.Name));
            }
    }

    private static readonly HashSet<Operator> AllowedBinary =
    [
        Operator.Addition, Operator.Subtraction, Operator.Multiplication, Operator.Division, Operator.Remainder,
        Operator.Equality, Operator.Inequality, Operator.StrictEquality, Operator.StrictInequality,
        Operator.LessThan, Operator.LessThanOrEqual, Operator.GreaterThan, Operator.GreaterThanOrEqual,
        Operator.LogicalAnd, Operator.LogicalOr, Operator.NullishCoalescing,
    ];

    private static string OperatorText(Operator op) => op switch
    {
        Operator.BitwiseAnd => "&", Operator.BitwiseOr => "|", Operator.BitwiseXor => "^", Operator.BitwiseNot => "~",
        Operator.LeftShift => "<<", Operator.RightShift => ">>", Operator.UnsignedRightShift => ">>>", Operator.Exponentiation => "**",
        Operator.In => "in", Operator.InstanceOf => "instanceof", Operator.TypeOf => "typeof", Operator.Void => "void", Operator.Delete => "delete",
        _ => op.ToString(),
    };

    /// <summary>Evaluates; <paramref name="resolve"/> gives the value of each variable the expression uses (Found = false: undefined).
    /// Throws <see cref="ExpressionException"/>.</summary>
    public JsonNode? Eval(string source, Func<string, (bool Found, JsonNode? Value)> resolve)
    {
        var c = Compile(source);
        if (c.SyntaxError is not null) throw new ExpressionException(c.SyntaxError);
        var vars = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var id in c.Identifiers)
        {
            if (id is "undefined" or "NaN" or "Infinity" || Helpers.Contains(id)) continue;
            var (found, value) = resolve(id);
            if (found) vars[c.Renamed.TryGetValue(id, out var runnable) ? runnable : id] = value;
        }
        // the context variable each helper it calls reads (today() and age() the day, currentUser() the person …)
        foreach (var call in c.Calls)
            if (ExprContext.Reads.TryGetValue(call, out var name) && !vars.ContainsKey(name) && resolve(name) is (true, var value))
                vars[name] = value;
        return engine.Evaluate(c.Runnable, vars);
    }

    /// <summary>Like the web's tryEval: an error gives <paramref name="fallback"/>.</summary>
    public JsonNode? TryEval(string? source, Func<string, (bool Found, JsonNode? Value)> resolve, JsonNode? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(source)) return fallback?.DeepClone();
        try { return Eval(source, resolve); }
        catch (ExpressionException) { return fallback?.DeepClone(); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or JsonException) { return fallback?.DeepClone(); }
    }

    /// <summary>!!tryEval(source, vars, fallback)</summary>
    public bool TryTruthy(string? source, Func<string, (bool Found, JsonNode? Value)> resolve, bool fallback)
    {
        if (string.IsNullOrWhiteSpace(source)) return fallback;
        try { return Truthy(Eval(source, resolve)); }
        catch (ExpressionException) { return fallback; }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or JsonException) { return fallback; }
    }

    /// <summary>JavaScript truthiness of a JSON result.</summary>
    public static bool Truthy(JsonNode? v) => v switch
    {
        null => false,
        JsonValue x => x.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined => false,
            JsonValueKind.Number => Model.J.Double(x) is var d && d != 0 && !double.IsNaN(d),
            JsonValueKind.String => x.GetValue<string>().Length > 0,
            _ => true,
        },
        _ => true,
    };

    /// <summary>Variables of a scope object (missing: undefined).</summary>
    public static Func<string, (bool, JsonNode?)> From(JsonObject scope, IReadOnlyDictionary<string, JsonNode?>? extra = null) => name =>
    {
        if (extra is not null && extra.TryGetValue(name, out var x)) return (true, x);
        return scope.TryGetPropertyValue(name, out var v) ? (true, v) : (false, null);
    };
}

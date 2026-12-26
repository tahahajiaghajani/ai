using System.Globalization;
using System.Text;
using Raval.Core.Persian;

namespace Raval.Modules.Reports;

/// <summary>A node of a formula measure's expression (<see cref="Formula"/>).</summary>
public abstract record FormulaNode;
/// <summary>A constant.</summary>
public sealed record FormulaNumber(decimal Value) : FormulaNode;
/// <summary>Another measure of the report: <c>m0</c> … (its index).</summary>
public sealed record FormulaRef(int Index) : FormulaNode;
public sealed record FormulaNeg(FormulaNode Operand) : FormulaNode;
/// <summary>+ - * /</summary>
public sealed record FormulaBinary(char Op, FormulaNode Left, FormulaNode Right) : FormulaNode;

/// <summary>A formula a person wrote that is not one: its Persian message.</summary>
public sealed class FormulaException(string message) : Exception(message);

/// <summary>
/// Formula measures («فرمول»): arithmetic over the report's other measures — <c>m0</c>, <c>m1</c> … —, numbers, + - * / (also × ÷)
/// and parentheses, e.g. <c>m1 / m0</c> or <c>(m0 - m1) * 100</c>. The text is parsed into a small tree and never reaches SQL as
/// text: <see cref="Sql"/> writes each measure's own aggregate expression, each number as a parameter and every division as
/// <c>/ nullif(…, 0)</c> (by zero: no value), and <see cref="Eval"/> computes the same over a row's values (rows a report fills in).
/// </summary>
public static class Formula
{
    public const int MaxLength = 200;
    public const int MaxNodes = 60;
    private const int MaxDepth = 20;

    public static FormulaNode Parse(string? text)
    {
        var s = (text ?? "").Trim();
        if (s.Length == 0) throw new FormulaException("فرمول خالی است.");
        if (s.Length > MaxLength) throw new FormulaException($"فرمول حداکثر {Periods.Fa(MaxLength)} نویسه دارد.");
        var p = new Parser(Tokens(s));
        var node = p.Expr(0);
        if (p.Peek is { } extra) throw new FormulaException($"«{extra.Text}» در فرمول جای درستی ندارد.");
        if (Count(node) > MaxNodes) throw new FormulaException("فرمول بیش از حد طولانی است.");
        return node;
    }

    /// <summary>The measures a formula reads (their indexes, each once).</summary>
    public static IReadOnlyList<int> Refs(FormulaNode n)
    {
        var refs = new List<int>();
        void Walk(FormulaNode x)
        {
            switch (x)
            {
                case FormulaRef r: if (!refs.Contains(r.Index)) refs.Add(r.Index); break;
                case FormulaNeg g: Walk(g.Operand); break;
                case FormulaBinary b: Walk(b.Left); Walk(b.Right); break;
            }
        }
        Walk(n);
        return refs;
    }

    /// <summary>SQL of the formula: each measure's expression (<paramref name="measure"/>, of its index) as numeric, each number a
    /// parameter, a division by zero null.</summary>
    public static string Sql(FormulaNode n, Func<int, string> measure, SqlParams ps) => n switch
    {
        FormulaNumber c => $"({ps.Add(c.Value)})::numeric",
        FormulaRef r => $"(({measure(r.Index)})::numeric)",
        FormulaNeg g => $"(-{Sql(g.Operand, measure, ps)})",
        FormulaBinary { Op: '/' } b => $"({Sql(b.Left, measure, ps)} / nullif({Sql(b.Right, measure, ps)}, 0))",
        FormulaBinary b => $"({Sql(b.Left, measure, ps)} {b.Op} {Sql(b.Right, measure, ps)})",
        _ => throw new ArgumentException("unknown formula node"),
    };

    /// <summary>The formula over a row's values as the database computes it: no value where a measure has none, or a division is by
    /// zero.</summary>
    public static decimal? Eval(FormulaNode n, Func<int, decimal?> value)
    {
        try
        {
            return n switch
            {
                FormulaNumber c => c.Value,
                FormulaRef r => value(r.Index),
                FormulaNeg g => -Eval(g.Operand, value),
                FormulaBinary b => (Eval(b.Left, value), Eval(b.Right, value)) switch
                {
                    (null, _) or (_, null) => null,
                    (var l, var r) => b.Op switch
                    {
                        '+' => l + r,
                        '-' => l - r,
                        '*' => l * r,
                        _ => r == 0 ? null : l / r,
                    },
                },
                _ => null,
            };
        }
        catch (OverflowException) { return null; }
    }

    /// <summary>The formula written plainly («m1 / m0», «(m0 - m1) * 100»), with each measure as <paramref name="name"/> calls it
    /// (its key by default); <paramref name="pretty"/> for people (× and ÷, Persian digits).</summary>
    public static string Text(FormulaNode n, Func<int, string>? name = null, bool pretty = false)
    {
        name ??= i => $"m{i}";
        string Sign(char op) => !pretty ? op.ToString() : op switch { '*' => "×", '/' => "÷", _ => op.ToString() };
        string Number(decimal v) => pretty ? PersianText.ToPersianDigits(v.ToString(CultureInfo.InvariantCulture)).Replace('.', '٫') : v.ToString(CultureInfo.InvariantCulture);
        static int Rank(FormulaNode x) => x switch { FormulaBinary { Op: '+' or '-' } => 1, FormulaBinary => 2, FormulaNeg => 3, _ => 4 };
        string Go(FormulaNode x) => x switch
        {
            FormulaNumber c => Number(c.Value),
            FormulaRef r => name(r.Index),
            FormulaNeg g => "-" + Wrap(g.Operand, Rank(g.Operand) < 3),
            // the right side of - and / keeps its parentheses at the same rank (a - (b - c))
            FormulaBinary b => Wrap(b.Left, Rank(b.Left) < Rank(b)) + $" {Sign(b.Op)} " + Wrap(b.Right, Rank(b.Right) < Rank(b) || Rank(b.Right) == Rank(b) && b.Op is '-' or '/'),
            _ => "",
        };
        string Wrap(FormulaNode x, bool paren) => paren ? $"({Go(x)})" : Go(x);
        return Go(n);
    }

    /// <summary>The formula with its measures renumbered (<paramref name="index"/>: old → new), for a spec whose measures moved.</summary>
    public static FormulaNode Renumber(FormulaNode n, Func<int, int> index) => n switch
    {
        FormulaRef r => new FormulaRef(index(r.Index)),
        FormulaNeg g => new FormulaNeg(Renumber(g.Operand, index)),
        FormulaBinary b => new FormulaBinary(b.Op, Renumber(b.Left, index), Renumber(b.Right, index)),
        _ => n,
    };

    private static int Count(FormulaNode n) => n switch
    {
        FormulaNeg g => 1 + Count(g.Operand),
        FormulaBinary b => 1 + Count(b.Left) + Count(b.Right),
        _ => 1,
    };

    // ------------------------------------------------------------------------------------------ parsing
    private enum T { Number, Ref, Op, Open, Close }
    private sealed record Token(T Kind, string Text, decimal Number = 0, int Ref = 0, char Op = ' ');

    private static List<Token> Tokens(string s)
    {
        var tokens = new List<Token>();
        var i = 0;
        static char Digit(char c) => c is >= '۰' and <= '۹' ? (char)('0' + (c - '۰')) : c is >= '٠' and <= '٩' ? (char)('0' + (c - '٠')) : c;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c) || c is '‌' or '‏' or '‎') { i++; continue; }
            var d = Digit(c);
            if (char.IsAsciiDigit(d) || (c is '.' or '٫' && i + 1 < s.Length && char.IsAsciiDigit(Digit(s[i + 1]))))
            {
                var sb = new StringBuilder();
                var start = i;
                var dot = false;
                while (i < s.Length)
                {
                    var x = Digit(s[i]);
                    if (char.IsAsciiDigit(x)) sb.Append(x);
                    else if (s[i] is '.' or '٫' && !dot) { dot = true; sb.Append('.'); }
                    else if (s[i] is ',' or '٬') { }
                    else break;
                    i++;
                }
                if (!decimal.TryParse(sb.ToString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
                    throw new FormulaException($"عدد «{s[start..i]}» در فرمول درست نیست.");
                tokens.Add(new Token(T.Number, s[start..i], value));
                continue;
            }
            if (c is 'm' or 'M')
            {
                var start = i++;
                var sb = new StringBuilder();
                while (i < s.Length && char.IsAsciiDigit(Digit(s[i]))) sb.Append(Digit(s[i++]));
                if (sb.Length == 0 || sb.Length > 2 || i < s.Length && char.IsLetter(s[i]))
                    throw new FormulaException($"«{s[start..Math.Min(s.Length, i + 1)]}» در فرمول شناخته نیست؛ سنجه‌ها را با m0، m1 … بنویسید.");
                tokens.Add(new Token(T.Ref, s[start..i], Ref: int.Parse(sb.ToString(), CultureInfo.InvariantCulture)));
                continue;
            }
            var op = c switch { '+' => '+', '-' or '−' => '-', '*' or '×' => '*', '/' or '÷' => '/', _ => ' ' };
            if (op != ' ') { tokens.Add(new Token(T.Op, c.ToString(), Op: op)); i++; continue; }
            if (c == '(') { tokens.Add(new Token(T.Open, "(")); i++; continue; }
            if (c == ')') { tokens.Add(new Token(T.Close, ")")); i++; continue; }
            throw new FormulaException($"«{c}» در فرمول شناخته نیست؛ فرمول سنجه‌ها (m0، m1 …)، عدد، + - * / و پرانتز دارد.");
        }
        return tokens;
    }

    private sealed class Parser(List<Token> tokens)
    {
        private int _at;
        public Token? Peek => _at < tokens.Count ? tokens[_at] : null;

        public FormulaNode Expr(int depth)
        {
            var left = Term(depth);
            while (Peek is { Kind: T.Op, Op: '+' or '-' } t)
            {
                _at++;
                left = new FormulaBinary(t.Op, left, Term(depth));
            }
            return left;
        }

        private FormulaNode Term(int depth)
        {
            var left = Unary(depth);
            while (Peek is { Kind: T.Op, Op: '*' or '/' } t)
            {
                _at++;
                left = new FormulaBinary(t.Op, left, Unary(depth));
            }
            return left;
        }

        private FormulaNode Unary(int depth)
        {
            if (depth > MaxDepth) throw new FormulaException("پرانتزها یا علامت‌های فرمول بیش از حد تودرتو هستند.");
            if (Peek is { Kind: T.Op, Op: '-' or '+' } t)
            {
                _at++;
                var x = Unary(depth + 1);
                return t.Op == '-' ? new FormulaNeg(x) : x;
            }
            return Primary(depth);
        }

        private FormulaNode Primary(int depth)
        {
            var t = Peek ?? throw new FormulaException("فرمول ناتمام است.");
            _at++;
            switch (t.Kind)
            {
                case T.Number: return new FormulaNumber(t.Number);
                case T.Ref: return new FormulaRef(t.Ref);
                case T.Open:
                    var inner = Expr(depth + 1);
                    if (Peek is not { Kind: T.Close }) throw new FormulaException("پرانتز فرمول بسته نشده است.");
                    _at++;
                    return inner;
                default:
                    throw new FormulaException($"«{t.Text}» در فرمول جای درستی ندارد.");
            }
        }
    }

    /// <summary>The formula's text for messages (Persian digits).</summary>
    public static string Fa(string text) => PersianText.ToPersianDigits(text);
}

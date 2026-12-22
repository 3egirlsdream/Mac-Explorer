using System.Globalization;
using System.Text.Json;
using MacExplorer.PluginSdk;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Pure C# hand-written declarative expression evaluator (NO JavaScript engine, zero reflection, NativeAOT-safe).
/// Supports literals, scoped paths ($item, $index, $count, $parent, a.b[0].c), arithmetic, comparisons,
/// logical operators, ternary (? :), and a strict whitelist of 14 pure helper functions.
/// Enforces hard limits: length <= 512, AST depth <= 16, evaluation steps <= 128.
/// </summary>
public sealed class PluginSafeExpression
{
    public const int MaxLength = 512;
    public const int MaxDepth = 16;
    public const int MaxSteps = 128;
    private const int MaxCacheEntries = 256;

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, ExprNode> Cache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> CacheOrder = new();

    private readonly ExprNode _root;
    public IReadOnlyCollection<string> Dependencies { get; }

    private PluginSafeExpression(ExprNode root, IReadOnlyCollection<string> deps)
    {
        _root = root;
        Dependencies = deps;
    }

    public static bool TryCompile(string? expression, out PluginSafeExpression? compiled)
    {
        compiled = null;
        if (string.IsNullOrWhiteSpace(expression) || expression.Length > MaxLength)
            return false;

        ExprNode root;
        lock (CacheLock)
        {
            if (Cache.TryGetValue(expression, out var cached))
            {
                root = cached;
            }
            else
            {
                try
                {
                    var tokens = Tokenize(expression);
                    var parser = new Parser(tokens);
                    root = parser.ParseExpression(0);
                    if (!parser.IsAtEnd)
                        return false;
                }
                catch
                {
                    return false;
                }
                if (Cache.Count >= MaxCacheEntries && CacheOrder.First is { } oldest)
                {
                    Cache.Remove(oldest.Value);
                    CacheOrder.RemoveFirst();
                }
                Cache[expression] = root;
                CacheOrder.AddLast(expression);
            }
        }

        var deps = new HashSet<string>(StringComparer.Ordinal);
        CollectDeps(root, deps);
        compiled = new PluginSafeExpression(root, deps);
        return true;
    }

    public JsonElement? Evaluate(Func<string, JsonElement?> resolvePath)
    {
        int steps = 0;
        try
        {
            var val = EvalNode(_root, resolvePath, ref steps);
            return ToJsonElement(val);
        }
        catch
        {
            return null;
        }
    }

    private static void CollectDeps(ExprNode node, HashSet<string> deps)
    {
        switch (node)
        {
            case PathNode p:
                deps.Add(p.Path);
                break;
            case UnaryNode u:
                CollectDeps(u.Operand, deps);
                break;
            case BinaryNode b:
                CollectDeps(b.Left, deps);
                CollectDeps(b.Right, deps);
                break;
            case TernaryNode t:
                CollectDeps(t.Cond, deps);
                CollectDeps(t.WhenTrue, deps);
                CollectDeps(t.WhenFalse, deps);
                break;
            case CallNode c:
                foreach (var arg in c.Args) CollectDeps(arg, deps);
                break;
        }
    }

    private static object? EvalNode(ExprNode node, Func<string, JsonElement?> resolvePath, ref int steps)
    {
        if (++steps > MaxSteps) throw new InvalidOperationException("Expression step limit exceeded.");
        return node switch
        {
            LiteralNode l => l.Value,
            PathNode p => FromJsonElement(resolvePath(p.Path)),
            UnaryNode u => EvalUnary(u, resolvePath, ref steps),
            BinaryNode b => EvalBinary(b, resolvePath, ref steps),
            TernaryNode t => IsTruthy(EvalNode(t.Cond, resolvePath, ref steps))
                ? EvalNode(t.WhenTrue, resolvePath, ref steps)
                : EvalNode(t.WhenFalse, resolvePath, ref steps),
            CallNode c => EvalCall(c, resolvePath, ref steps),
            _ => null
        };
    }

    private static object? EvalUnary(UnaryNode u, Func<string, JsonElement?> resolvePath, ref int steps)
    {
        var v = EvalNode(u.Operand, resolvePath, ref steps);
        return u.Op switch
        {
            "!" => !IsTruthy(v),
            "-" => TryToDouble(v, out var d) ? -d : null,
            "+" => TryToDouble(v, out var d) ? d : null,
            _ => null
        };
    }

    private static object? EvalBinary(BinaryNode b, Func<string, JsonElement?> resolvePath, ref int steps)
    {
        if (b.Op == "&&")
        {
            var left = EvalNode(b.Left, resolvePath, ref steps);
            return IsTruthy(left) ? EvalNode(b.Right, resolvePath, ref steps) : false;
        }
        if (b.Op == "||")
        {
            var left = EvalNode(b.Left, resolvePath, ref steps);
            return IsTruthy(left) ? left : EvalNode(b.Right, resolvePath, ref steps);
        }

        var l = EvalNode(b.Left, resolvePath, ref steps);
        var r = EvalNode(b.Right, resolvePath, ref steps);
        switch (b.Op)
        {
            case "+":
                if (l is string || r is string)
                    return FormatPlain(l) + FormatPlain(r);
                return TryToDouble(l, out var ad) && TryToDouble(r, out var bd) ? ad + bd : null;
            case "-":
                return TryToDouble(l, out var s1) && TryToDouble(r, out var s2) ? s1 - s2 : null;
            case "*":
                return TryToDouble(l, out var m1) && TryToDouble(r, out var m2) ? m1 * m2 : null;
            case "/":
                if (TryToDouble(l, out var d1) && TryToDouble(r, out var d2) && Math.Abs(d2) > 1e-12)
                    return d1 / d2;
                return null;
            case "%":
                if (TryToDouble(l, out var r1) && TryToDouble(r, out var r2) && Math.Abs(r2) > 1e-12)
                    return r1 % r2;
                return null;
            case "==":
                return ValuesEqual(l, r);
            case "!=":
                return !ValuesEqual(l, r);
            case ">":
                return CompareValues(l, r) is > 0;
            case ">=":
                return CompareValues(l, r) is >= 0;
            case "<":
                return CompareValues(l, r) is < 0;
            case "<=":
                return CompareValues(l, r) is <= 0;
            default:
                return null;
        }
    }

    private static readonly HashSet<string> AllowedFunctions = new(StringComparer.Ordinal)
    {
        "min", "max", "clamp", "round", "floor", "ceil", "abs",
        "len", "upper", "lower", "trim", "coalesce", "concat", "string"
    };

    private static object? EvalCall(CallNode c, Func<string, JsonElement?> resolvePath, ref int steps)
    {
        var args = new object?[c.Args.Length];
        for (int i = 0; i < c.Args.Length; i++)
            args[i] = EvalNode(c.Args[i], resolvePath, ref steps);

        return c.Name switch
        {
            "min" => args.Length >= 2 && TryToDouble(args[0], out var a) && TryToDouble(args[1], out var b) ? Math.Min(a, b) : null,
            "max" => args.Length >= 2 && TryToDouble(args[0], out var a) && TryToDouble(args[1], out var b) ? Math.Max(a, b) : null,
            "clamp" => args.Length >= 3 && TryToDouble(args[0], out var v) && TryToDouble(args[1], out var lo) && TryToDouble(args[2], out var hi)
                ? Math.Clamp(v, Math.Min(lo, hi), Math.Max(lo, hi)) : null,
            "round" => args.Length >= 1 && TryToDouble(args[0], out var rv)
                ? (args.Length >= 2 && TryToDouble(args[1], out var digits)
                    ? Math.Round(rv, Math.Clamp((int)digits, 0, 10))
                    : Math.Round(rv))
                : null,
            "floor" => args.Length >= 1 && TryToDouble(args[0], out var fv) ? Math.Floor(fv) : null,
            "ceil" => args.Length >= 1 && TryToDouble(args[0], out var cv) ? Math.Ceiling(cv) : null,
            "abs" => args.Length >= 1 && TryToDouble(args[0], out var av) ? Math.Abs(av) : null,
            "len" => args.Length >= 1 ? args[0] switch
            {
                string s => (double)s.Length,
                JsonElement { ValueKind: JsonValueKind.Array } arr => (double)arr.GetArrayLength(),
                JsonElement { ValueKind: JsonValueKind.Object } obj => (double)obj.EnumerateObject().Count(),
                _ => 0d
            } : 0d,
            "upper" => args.Length >= 1 ? FormatPlain(args[0]).ToUpperInvariant() : "",
            "lower" => args.Length >= 1 ? FormatPlain(args[0]).ToLowerInvariant() : "",
            "trim" => args.Length >= 1 ? FormatPlain(args[0]).Trim() : "",
            "string" => args.Length >= 1 ? FormatPlain(args[0]) : "",
            "concat" => string.Concat(args.Select(FormatPlain)),
            "coalesce" => args.FirstOrDefault(a => a != null && (a is not string s || !string.IsNullOrEmpty(s))),
            _ => null
        };
    }

    private static object? FromJsonElement(JsonElement? el)
    {
        if (el is null) return null;
        return el.Value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when el.Value.TryGetDouble(out var d) => d,
            JsonValueKind.String => el.Value.GetString() ?? "",
            _ => el.Value
        };
    }

    private static JsonElement? ToJsonElement(object? val) => val switch
    {
        null => null,
        bool b => JsonSerializer.SerializeToElement(b, PluginJsonContext.Default.Boolean),
        double d when double.IsFinite(d) => JsonSerializer.SerializeToElement(d, PluginJsonContext.Default.Double),
        string s => JsonSerializer.SerializeToElement(s, PluginJsonContext.Default.String),
        JsonElement el => el,
        _ => null
    };

    private static bool IsTruthy(object? val) => val switch
    {
        null => false,
        bool b => b,
        double d => double.IsFinite(d) && Math.Abs(d) > double.Epsilon,
        string s => !string.IsNullOrEmpty(s),
        JsonElement el => PluginDataModel.IsTruthy(el),
        _ => false
    };

    private static bool TryToDouble(object? val, out double d)
    {
        switch (val)
        {
            case double dv when double.IsFinite(dv):
                d = dv;
                return true;
            case bool b:
                d = b ? 1 : 0;
                return true;
            case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed):
                d = parsed;
                return true;
            default:
                d = 0;
                return false;
        }
    }

    private static string FormatPlain(object? val) => val switch
    {
        null => "",
        bool b => b ? "true" : "false",
        double d => d == Math.Truncate(d) && Math.Abs(d) < 1e15
            ? ((long)d).ToString(CultureInfo.InvariantCulture)
            : d.ToString(CultureInfo.InvariantCulture),
        string s => s,
        JsonElement el => el.GetRawText(),
        _ => ""
    };

    private static bool ValuesEqual(object? a, object? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        if (a is bool ba && b is bool bb) return ba == bb;
        if (TryToDouble(a, out var da) && TryToDouble(b, out var db)) return Math.Abs(da - db) < 1e-9;
        if (a is string sa && b is string sb) return string.Equals(sa, sb, StringComparison.Ordinal);
        return false;
    }

    private static int? CompareValues(object? a, object? b)
    {
        if (TryToDouble(a, out var da) && TryToDouble(b, out var db))
            return da.CompareTo(db);
        if (a is string sa && b is string sb)
            return string.Compare(sa, sb, StringComparison.Ordinal);
        return null;
    }

    // ── Lexer ────────────────────────────────────────────────────────────────

    private enum TokenKind { Number, String, Ident, Op, LParen, RParen, Comma, Question, Colon, End }
    private readonly record struct Token(TokenKind Kind, string Text, double NumberValue = 0);

    private static List<Token> Tokenize(string s)
    {
        var list = new List<Token>();
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (char.IsDigit(c) || (c == '.' && i + 1 < s.Length && char.IsDigit(s[i + 1])))
            {
                int start = i;
                while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
                var numText = s[start..i];
                if (!double.TryParse(numText, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                    throw new FormatException("Invalid number.");
                list.Add(new Token(TokenKind.Number, numText, num));
                continue;
            }

            if (c is '\'' or '"')
            {
                char quote = c;
                i++;
                var sb = new System.Text.StringBuilder();
                while (i < s.Length && s[i] != quote)
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        i++;
                        sb.Append(s[i] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => s[i] });
                    }
                    else
                    {
                        sb.Append(s[i]);
                    }
                    i++;
                }
                if (i >= s.Length) throw new FormatException("Unterminated string literal.");
                i++;
                list.Add(new Token(TokenKind.String, sb.ToString()));
                continue;
            }

            if (char.IsLetter(c) || c is '_' or '$')
            {
                int start = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '_' or '$' or '.' or '[' or ']'))
                    i++;
                list.Add(new Token(TokenKind.Ident, s[start..i]));
                continue;
            }

            if (i + 1 < s.Length)
            {
                var two = s.Substring(i, 2);
                if (two is "==" or "!=" or ">=" or "<=" or "&&" or "||")
                {
                    list.Add(new Token(TokenKind.Op, two));
                    i += 2;
                    continue;
                }
            }

            switch (c)
            {
                case '+': case '-': case '*': case '/': case '%': case '>': case '<': case '!':
                    list.Add(new Token(TokenKind.Op, c.ToString()));
                    break;
                case '(': list.Add(new Token(TokenKind.LParen, "(")); break;
                case ')': list.Add(new Token(TokenKind.RParen, ")")); break;
                case ',': list.Add(new Token(TokenKind.Comma, ",")); break;
                case '?': list.Add(new Token(TokenKind.Question, "?")); break;
                case ':': list.Add(new Token(TokenKind.Colon, ":")); break;
                default: throw new FormatException($"Unexpected char: {c}");
            }
            i++;
        }
        list.Add(new Token(TokenKind.End, ""));
        return list;
    }

    // ── Recursive Descent Parser ─────────────────────────────────────────────

    private sealed class Parser(List<Token> tokens)
    {
        private int _pos;
        private Token Current => tokens[Math.Min(_pos, tokens.Count - 1)];
        public bool IsAtEnd => Current.Kind == TokenKind.End;
        private Token Advance() => tokens[Math.Min(_pos++, tokens.Count - 1)];

        public ExprNode ParseExpression(int depth)
        {
            if (depth > MaxDepth) throw new FormatException("Expression depth limit exceeded.");
            return ParseTernary(depth + 1);
        }

        private ExprNode ParseTernary(int depth)
        {
            var cond = ParseOr(depth);
            if (Current.Kind == TokenKind.Question)
            {
                Advance();
                var t = ParseExpression(depth + 1);
                if (Current.Kind != TokenKind.Colon) throw new FormatException("Expected ':'.");
                Advance();
                var f = ParseExpression(depth + 1);
                return new TernaryNode(cond, t, f);
            }
            return cond;
        }

        private ExprNode ParseOr(int depth)
        {
            var left = ParseAnd(depth);
            while (Current.Kind == TokenKind.Op && Current.Text == "||")
            {
                Advance();
                left = new BinaryNode("||", left, ParseAnd(depth));
            }
            return left;
        }

        private ExprNode ParseAnd(int depth)
        {
            var left = ParseEquality(depth);
            while (Current.Kind == TokenKind.Op && Current.Text == "&&")
            {
                Advance();
                left = new BinaryNode("&&", left, ParseEquality(depth));
            }
            return left;
        }

        private ExprNode ParseEquality(int depth)
        {
            var left = ParseComparison(depth);
            while (Current.Kind == TokenKind.Op && Current.Text is "==" or "!=")
            {
                var op = Advance().Text;
                left = new BinaryNode(op, left, ParseComparison(depth));
            }
            return left;
        }

        private ExprNode ParseComparison(int depth)
        {
            var left = ParseAdditive(depth);
            while (Current.Kind == TokenKind.Op && Current.Text is ">" or ">=" or "<" or "<=")
            {
                var op = Advance().Text;
                left = new BinaryNode(op, left, ParseAdditive(depth));
            }
            return left;
        }

        private ExprNode ParseAdditive(int depth)
        {
            var left = ParseMultiplicative(depth);
            while (Current.Kind == TokenKind.Op && Current.Text is "+" or "-")
            {
                var op = Advance().Text;
                left = new BinaryNode(op, left, ParseMultiplicative(depth));
            }
            return left;
        }

        private ExprNode ParseMultiplicative(int depth)
        {
            var left = ParseUnary(depth);
            while (Current.Kind == TokenKind.Op && Current.Text is "*" or "/" or "%")
            {
                var op = Advance().Text;
                left = new BinaryNode(op, left, ParseUnary(depth));
            }
            return left;
        }

        private ExprNode ParseUnary(int depth)
        {
            if (depth > MaxDepth) throw new FormatException("Expression depth limit exceeded.");
            if (Current.Kind == TokenKind.Op && Current.Text is "!" or "-" or "+")
            {
                var op = Advance().Text;
                return new UnaryNode(op, ParseUnary(depth + 1));
            }
            return ParsePrimary(depth);
        }

        private ExprNode ParsePrimary(int depth)
        {
            if (depth > MaxDepth) throw new FormatException("Expression depth limit exceeded.");
            var tok = Current;
            switch (tok.Kind)
            {
                case TokenKind.Number:
                    Advance();
                    return new LiteralNode(tok.NumberValue);
                case TokenKind.String:
                    Advance();
                    return new LiteralNode(tok.Text);
                case TokenKind.Ident:
                    Advance();
                    if (tok.Text == "true") return new LiteralNode(true);
                    if (tok.Text == "false") return new LiteralNode(false);
                    if (tok.Text == "null") return new LiteralNode(null);
                    if (Current.Kind == TokenKind.LParen)
                    {
                        Advance();
                        var args = new List<ExprNode>();
                        if (Current.Kind != TokenKind.RParen)
                        {
                            while (true)
                            {
                                args.Add(ParseExpression(depth + 1));
                                if (Current.Kind == TokenKind.Comma) { Advance(); continue; }
                                break;
                            }
                        }
                        if (Current.Kind != TokenKind.RParen) throw new FormatException("Expected ')'.");
                        Advance();
                        var fnName = tok.Text.ToLowerInvariant();
                        if (!AllowedFunctions.Contains(fnName))
                            throw new FormatException($"Unknown function: {tok.Text}");
                        return new CallNode(fnName, args.ToArray());
                    }
                    return new PathNode(tok.Text);
                case TokenKind.LParen:
                    Advance();
                    var inner = ParseExpression(depth + 1);
                    if (Current.Kind != TokenKind.RParen) throw new FormatException("Expected ')'.");
                    Advance();
                    return inner;
                default:
                    throw new FormatException($"Unexpected token: {tok.Text}");
            }
        }
    }

    private abstract record ExprNode;
    private sealed record LiteralNode(object? Value) : ExprNode;
    private sealed record PathNode(string Path) : ExprNode;
    private sealed record UnaryNode(string Op, ExprNode Operand) : ExprNode;
    private sealed record BinaryNode(string Op, ExprNode Left, ExprNode Right) : ExprNode;
    private sealed record TernaryNode(ExprNode Cond, ExprNode WhenTrue, ExprNode WhenFalse) : ExprNode;
    private sealed record CallNode(string Name, ExprNode[] Args) : ExprNode;
}

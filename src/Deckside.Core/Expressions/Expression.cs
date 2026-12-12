using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Deckside.Core.Expressions;

/// <summary>What an expression can read while it is evaluated.</summary>
public interface IExpressionContext
{
    /// <summary>A field typed in the form (<c>given</c>, <c>surname</c>, <c>office</c>...). Null if it does not exist.</summary>
    string? Field(string name);

    /// <summary>A value computed before (<c>$sam</c>, <c>$mail</c>, <c>$displayName</c>...). Null if it does not exist.</summary>
    string? Reference(string name);

    /// <summary>Current value of an attribute of the object (offboarding: <c>attr("title")</c>). Null when there is no object.</summary>
    string? Attribute(string name);

    CultureInfo Culture { get; }

    DateTimeOffset Now { get; }
}

/// <summary>An error in an expression of the settings, with the position (0-based) where it was found.</summary>
public sealed class ExpressionException(string message, int position) : Exception(message + " (position " + (position + 1).ToString(CultureInfo.InvariantCulture) + ")")
{
    public int Position { get; } = position;
}

/// <summary>
/// The small expression language of the procedures, in the spirit of a PowerShell one-liner:
/// <code>upper(trim(surname)) + " " + proper(trim(given))</code>
/// <list type="bullet">
/// <item>Texts in "double" or 'single' quotes; numbers; <c>+</c> joins texts; parentheses group.</item>
/// <item><c>name</c> is a form field; <c>$name</c> is a value computed before (<c>$sam</c>, <c>$mail</c>...).</item>
/// <item>Functions: see <see cref="Functions"/>. Names ignore case.</item>
/// </list>
/// Everything is text. A missing field is an empty text. Regular expressions run with a time limit.
/// </summary>
public sealed class Expression
{
    /// <summary>Function name → (minimum, maximum) number of arguments, and a short help line for the Settings page.</summary>
    public static readonly IReadOnlyDictionary<string, (int Min, int Max, string Help)> Functions =
        new Dictionary<string, (int, int, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["upper"] = (1, 1, "upper(x): UPPER CASE"),
            ["lower"] = (1, 1, "lower(x): lower case"),
            ["proper"] = (1, 1, "proper(x): Title Case (each word)"),
            ["trim"] = (1, 1, "trim(x): no spaces at the ends, single spaces inside"),
            ["noaccents"] = (1, 1, "noaccents(x): á→a, ñ→n, ü→u..."),
            ["nospaces"] = (1, 1, "nospaces(x): removes every space"),
            ["alnum"] = (1, 1, "alnum(x): keeps only letters and digits"),
            ["first"] = (1, 1, "first(x): first word"),
            ["initial"] = (1, 1, "initial(x): first letter"),
            ["left"] = (2, 2, "left(x, n): first n characters"),
            ["right"] = (2, 2, "right(x, n): last n characters"),
            ["pad"] = (2, 3, "pad(x, n, \"0\"): pads on the left up to n characters"),
            ["replace"] = (3, 3, "replace(x, \"regex\", \"new\"): regular-expression replace ($1 = group 1)"),
            ["match"] = (2, 3, "match(x, \"regex\", group): the matched text (or group), empty if no match"),
            ["ifempty"] = (2, 2, "ifempty(x, y): y when x is empty"),
            ["ifnotempty"] = (2, 2, "ifnotempty(x, y): y when x is not empty, else empty"),
            ["join"] = (2, 20, "join(\"-\", a, b, ...): the non-empty values joined with the separator"),
            ["attr"] = (1, 1, "attr(\"title\"): current value of an attribute of the account (offboarding)"),
            ["date"] = (1, 3, "date(\"MMM d, yyyy\", \"+1M\", \"en-US\"): today, with optional offset (d, w, M, y) and culture"),
        };

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly ConcurrentDictionary<string, Regex> RegexCache = new(StringComparer.Ordinal);

    private readonly Node root;

    private Expression(string text, Node root)
    {
        Text = text;
        this.root = root;
    }

    public string Text { get; }

    /// <summary>Form fields this expression reads.</summary>
    public IReadOnlyCollection<string> Fields => [.. Walk(root).OfType<FieldNode>().Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Computed values (<c>$name</c>) this expression reads.</summary>
    public IReadOnlyCollection<string> References => [.. Walk(root).OfType<ReferenceNode>().Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Attributes read with a literal name, <c>attr("title")</c>, so the caller can request them.</summary>
    public IReadOnlyCollection<string> AttributeNames =>
        [.. Walk(root).OfType<CallNode>().Where(c => string.Equals(c.Name, "attr", StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Children.FirstOrDefault()).OfType<LiteralNode>().Select(l => l.Value).Distinct(StringComparer.OrdinalIgnoreCase)];

    public bool UsesAttributes => Walk(root).OfType<CallNode>().Any(c => string.Equals(c.Name, "attr", StringComparison.OrdinalIgnoreCase));

    public static Expression Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parser = new Parser(text);
        var node = parser.ParseExpression();
        parser.ExpectEnd();
        return new Expression(text, node);
    }

    public static bool TryParse(string? text, out Expression? expression, out string? error)
    {
        try
        {
            expression = Parse(text ?? "");
            error = null;
            return true;
        }
        catch (ExpressionException ex)
        {
            expression = null;
            error = ex.Message;
            return false;
        }
    }

    public string Evaluate(IExpressionContext context) => root.Evaluate(context);

    public override string ToString() => Text;

    private static IEnumerable<Node> Walk(Node node)
    {
        yield return node;
        foreach (var child in node.Children)
        {
            foreach (var n in Walk(child))
            {
                yield return n;
            }
        }
    }

    internal static Regex RegexFor(string pattern, int position)
    {
        try
        {
            return RegexCache.GetOrAdd(pattern, p => new Regex(p, RegexOptions.CultureInvariant, RegexTimeout));
        }
        catch (ArgumentException ex)
        {
            throw new ExpressionException("Invalid regular expression: " + ex.Message, position);
        }
    }

    // ------------------------------------------------------------------ nodes

    private abstract class Node(int position)
    {
        public int Position { get; } = position;

        public virtual IEnumerable<Node> Children => [];

        public abstract string Evaluate(IExpressionContext c);
    }

    private sealed class LiteralNode(string value, int position) : Node(position)
    {
        public string Value { get; } = value;

        public override string Evaluate(IExpressionContext c) => Value;
    }

    private sealed class FieldNode(string name, int position) : Node(position)
    {
        public string Name { get; } = name;

        public override string Evaluate(IExpressionContext c) => c.Field(Name) ?? "";
    }

    private sealed class ReferenceNode(string name, int position) : Node(position)
    {
        public string Name { get; } = name;

        public override string Evaluate(IExpressionContext c) => c.Reference(Name) ?? "";
    }

    private sealed class ConcatNode(IReadOnlyList<Node> parts, int position) : Node(position)
    {
        public override IEnumerable<Node> Children => parts;

        public override string Evaluate(IExpressionContext c) => string.Concat(parts.Select(p => p.Evaluate(c)));
    }

    private sealed class CallNode(string name, IReadOnlyList<Node> args, int position) : Node(position)
    {
        public string Name { get; } = name;

        public override IEnumerable<Node> Children => args;

        public override string Evaluate(IExpressionContext c)
        {
            string A(int i) => args[i].Evaluate(c);
            int N(int i)
            {
                var text = A(i);
                return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0
                    ? n
                    : throw new ExpressionException(Name + ": \"" + text + "\" is not a number", args[i].Position);
            }

            try
            {
                return Name.ToLowerInvariant() switch
                {
                    "upper" => A(0).ToUpper(c.Culture),
                    "lower" => A(0).ToLower(c.Culture),
                    "proper" => c.Culture.TextInfo.ToTitleCase(A(0).ToLower(c.Culture)),
                    "trim" => string.Join(' ', A(0).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
                    "noaccents" => TextRules.RemoveAccents(A(0)),
                    "nospaces" => string.Concat(A(0).Where(ch => !char.IsWhiteSpace(ch))),
                    "alnum" => string.Concat(A(0).Where(char.IsLetterOrDigit)),
                    "first" => A(0).Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "",
                    "initial" => A(0).Trim() is { Length: > 0 } s ? s[..1] : "",
                    "left" => A(0) is var l && N(1) < l.Length ? l[..N(1)] : A(0),
                    "right" => A(0) is var r && N(1) < r.Length ? r[^N(1)..] : A(0),
                    "pad" => A(0).PadLeft(N(1), args.Count > 2 && A(2).Length > 0 ? A(2)[0] : ' '),
                    "replace" => RegexFor(A(1), args[1].Position).Replace(A(0), A(2)),
                    "match" => Match(c),
                    "ifempty" => A(0) is { Length: > 0 } v ? v : A(1),
                    "ifnotempty" => A(0).Length > 0 ? A(1) : "",
                    "join" => string.Join(A(0), args.Skip(1).Select(a => a.Evaluate(c)).Where(v => v.Length > 0)),
                    "attr" => c.Attribute(A(0)) ?? "",
                    "date" => Date(c),
                    _ => throw new ExpressionException("Unknown function " + Name, Position),
                };
            }
            catch (RegexMatchTimeoutException)
            {
                throw new ExpressionException(Name + ": the regular expression took too long", Position);
            }
        }

        private string Match(IExpressionContext c)
        {
            var m = RegexFor(args[1].Evaluate(c), args[1].Position).Match(args[0].Evaluate(c));
            if (!m.Success)
            {
                return "";
            }

            if (args.Count < 3)
            {
                return m.Value;
            }

            var group = args[2].Evaluate(c);
            return int.TryParse(group, NumberStyles.Integer, CultureInfo.InvariantCulture, out var g) ? m.Groups[g].Value : m.Groups[group].Value;
        }

        private string Date(IExpressionContext c)
        {
            var format = args[0].Evaluate(c);
            var when = c.Now.ToLocalTime();
            if (args.Count > 1 && args[1].Evaluate(c) is { Length: > 0 } offset)
            {
                when = TextRules.AddOffset(when, offset) ?? throw new ExpressionException("date: invalid offset \"" + offset + "\" (use +1M, -7d, +2w, +1y)", args[1].Position);
            }

            var culture = c.Culture;
            if (args.Count > 2 && args[2].Evaluate(c) is { Length: > 0 } name)
            {
                try
                {
                    culture = CultureInfo.GetCultureInfo(name);
                }
                catch (CultureNotFoundException)
                {
                    throw new ExpressionException("date: unknown culture \"" + name + "\"", args[2].Position);
                }
            }

            try
            {
                return when.ToString(format, culture);
            }
            catch (FormatException)
            {
                throw new ExpressionException("date: invalid format \"" + format + "\"", args[0].Position);
            }
        }
    }

    // ------------------------------------------------------------------ parser

    private sealed class Parser(string text)
    {
        private int pos;

        public Node ParseExpression()
        {
            SkipSpaces();
            var start = pos;
            var parts = new List<Node> { ParseTerm() };
            SkipSpaces();
            while (Peek() == '+')
            {
                pos++;
                SkipSpaces();
                parts.Add(ParseTerm());
                SkipSpaces();
            }

            return parts.Count == 1 ? parts[0] : new ConcatNode(parts, start);
        }

        public void ExpectEnd()
        {
            SkipSpaces();
            if (pos < text.Length)
            {
                throw new ExpressionException("Unexpected '" + text[pos] + "' (use + to join texts)", pos);
            }
        }

        private Node ParseTerm()
        {
            SkipSpaces();
            var start = pos;
            var c = Peek();
            if (c is '"' or '\'')
            {
                return new LiteralNode(ReadString(c), start);
            }

            if (c == '(')
            {
                pos++;
                var inner = ParseExpression();
                Expect(')');
                return inner;
            }

            if (char.IsAsciiDigit(c))
            {
                while (char.IsAsciiDigit(Peek()))
                {
                    pos++;
                }

                return new LiteralNode(text[start..pos], start);
            }

            if (c == '$')
            {
                pos++;
                var refName = ReadName();
                return new ReferenceNode(refName, start);
            }

            if (char.IsLetter(c) || c == '_')
            {
                var name = ReadName();
                SkipSpaces();
                if (Peek() != '(')
                {
                    return new FieldNode(name, start);
                }

                if (!Functions.TryGetValue(name, out var arity))
                {
                    throw new ExpressionException("Unknown function " + name, start);
                }

                pos++;
                var args = new List<Node>();
                SkipSpaces();
                if (Peek() != ')')
                {
                    args.Add(ParseExpression());
                    while (Peek() == ',')
                    {
                        pos++;
                        args.Add(ParseExpression());
                    }
                }

                Expect(')');
                if (args.Count < arity.Min || args.Count > arity.Max)
                {
                    throw new ExpressionException(name + " takes " + (arity.Min == arity.Max ? arity.Min.ToString(CultureInfo.InvariantCulture) : arity.Min.ToString(CultureInfo.InvariantCulture) + "-" + arity.Max.ToString(CultureInfo.InvariantCulture)) + " arguments", start);
                }

                // Literal regular expressions are checked now, so a bad one is reported when the settings are loaded.
                if (name.Equals("replace", StringComparison.OrdinalIgnoreCase) || name.Equals("match", StringComparison.OrdinalIgnoreCase))
                {
                    if (args[1] is LiteralNode pattern)
                    {
                        RegexFor(pattern.Value, pattern.Position);
                    }
                }

                return new CallNode(name, args, start);
            }

            throw new ExpressionException(pos >= text.Length ? "The expression is incomplete" : "Unexpected '" + c + "'", pos);
        }

        private string ReadName()
        {
            var start = pos;
            while (char.IsLetterOrDigit(Peek()) || Peek() == '_')
            {
                pos++;
            }

            if (pos == start)
            {
                throw new ExpressionException("A name was expected", pos);
            }

            return text[start..pos];
        }

        private string ReadString(char quote)
        {
            var start = pos;
            pos++;
            var sb = new StringBuilder();
            while (pos < text.Length)
            {
                var ch = text[pos++];
                if (ch == quote)
                {
                    // A doubled quote is a literal quote ('it''s', as in PowerShell).
                    if (Peek() == quote)
                    {
                        sb.Append(quote);
                        pos++;
                        continue;
                    }

                    return sb.ToString();
                }

                if (ch == '\\' && quote == '"' && pos < text.Length && text[pos] is '"' or '\\')
                {
                    sb.Append(text[pos++]);
                    continue;
                }

                sb.Append(ch);
            }

            throw new ExpressionException("Unclosed text", start);
        }

        private void Expect(char c)
        {
            SkipSpaces();
            if (Peek() != c)
            {
                throw new ExpressionException("'" + c + "' was expected", pos);
            }

            pos++;
        }

        private char Peek() => pos < text.Length ? text[pos] : '\0';

        private void SkipSpaces()
        {
            while (pos < text.Length && char.IsWhiteSpace(text[pos]))
            {
                pos++;
            }
        }
    }
}

/// <summary>Text helpers shared by the expressions.</summary>
public static class TextRules
{
    /// <summary>Removes accents and similar marks keeping case and spaces: <c>Peña Núñez</c> → <c>Pena Nunez</c>.</summary>
    public static string RemoveAccents(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            sb.Append(ch switch
            {
                'ß' => "ss",
                'Æ' => "AE",
                'æ' => "ae",
                'Ø' => "O",
                'ø' => "o",
                'Ł' => "L",
                'ł' => "l",
                'Đ' => "D",
                'đ' => "d",
                _ => ch.ToString(),
            });
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary><c>+1M</c>, <c>-7d</c>, <c>+2w</c>, <c>+1y</c>, <c>+12h</c>. Null if the text is not an offset.</summary>
    public static DateTimeOffset? AddOffset(DateTimeOffset when, string offset)
    {
        var m = Regex.Match(offset.Trim(), @"^([+-]?)(\d{1,4})\s*([dwMyh])$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (!m.Success)
        {
            return null;
        }

        var n = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * (m.Groups[1].Value == "-" ? -1 : 1);
        return m.Groups[3].Value switch
        {
            "d" => when.AddDays(n),
            "w" => when.AddDays(7 * n),
            "M" => when.AddMonths(n),
            "y" => when.AddYears(n),
            _ => when.AddHours(n),
        };
    }
}

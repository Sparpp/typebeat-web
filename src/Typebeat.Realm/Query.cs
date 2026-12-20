using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;

namespace Realms
{
    public readonly struct QueryArgument
    {
        internal readonly object? Value;

        private QueryArgument(object? value)
        {
            Value = value;
        }

        public static implicit operator QueryArgument(string? value) => new QueryArgument(value);
        public static implicit operator QueryArgument(bool value) => new QueryArgument(value);
        public static implicit operator QueryArgument(bool? value) => new QueryArgument(value);
        public static implicit operator QueryArgument(char value) => new QueryArgument(value);
        public static implicit operator QueryArgument(byte value) => new QueryArgument(value);
        public static implicit operator QueryArgument(short value) => new QueryArgument(value);
        public static implicit operator QueryArgument(int value) => new QueryArgument(value);
        public static implicit operator QueryArgument(int? value) => new QueryArgument(value);
        public static implicit operator QueryArgument(long value) => new QueryArgument(value);
        public static implicit operator QueryArgument(long? value) => new QueryArgument(value);
        public static implicit operator QueryArgument(float value) => new QueryArgument(value);
        public static implicit operator QueryArgument(float? value) => new QueryArgument(value);
        public static implicit operator QueryArgument(double value) => new QueryArgument(value);
        public static implicit operator QueryArgument(double? value) => new QueryArgument(value);
        public static implicit operator QueryArgument(decimal value) => new QueryArgument(value);
        public static implicit operator QueryArgument(decimal? value) => new QueryArgument(value);
        public static implicit operator QueryArgument(DateTimeOffset value) => new QueryArgument(value);
        public static implicit operator QueryArgument(DateTimeOffset? value) => new QueryArgument(value);
        public static implicit operator QueryArgument(Guid value) => new QueryArgument(value);
        public static implicit operator QueryArgument(Guid? value) => new QueryArgument(value);
        public static implicit operator QueryArgument(byte[]? value) => new QueryArgument(value);
        public static implicit operator QueryArgument(RealmValue value) => new QueryArgument(value.AsAny());
        public static implicit operator QueryArgument(RealmObjectBase? value) => new QueryArgument(value);
    }

    /// <summary>
    /// The part of the Realm Query Language the client uses: property paths (with ANY/ALL/NONE and @count),
    /// comparisons, IN lists, string operators, AND/OR/NOT and $n arguments.
    /// </summary>
    internal static class QueryParser
    {
        public static Expression<Func<T, bool>> Parse<T>(string predicate, QueryArgument[] arguments)
        {
            var parser = new Parser(Tokenize(predicate), arguments.Select(a => a.Value).ToArray());
            var node = parser.ParseExpression();
            parser.ExpectEnd();

            Func<object, bool> evaluate = item => node.Test(item);
            var parameter = Expression.Parameter(typeof(T), "x");
            var call = Expression.Invoke(Expression.Constant(evaluate), Expression.Convert(parameter, typeof(object)));
            return Expression.Lambda<Func<T, bool>>(call, parameter);
        }

        private enum TokenKind
        {
            Word,
            Number,
            String,
            Argument,
            Symbol,
            End,
        }

        private readonly record struct Token(TokenKind Kind, string Text);

        private static List<Token> Tokenize(string text)
        {
            var tokens = new List<Token>();
            int i = 0;

            while (i < text.Length)
            {
                char c = text[i];

                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                if (c is '\'' or '"')
                {
                    int end = text.IndexOf(c, i + 1);
                    if (end < 0) throw new FormatException("Unterminated string in query.");
                    tokens.Add(new Token(TokenKind.String, text[(i + 1)..end]));
                    i = end + 1;
                    continue;
                }

                if (c == '$')
                {
                    int start = ++i;
                    while (i < text.Length && char.IsDigit(text[i])) i++;
                    tokens.Add(new Token(TokenKind.Argument, text[start..i]));
                    continue;
                }

                if (char.IsDigit(c) || (c == '-' && i + 1 < text.Length && char.IsDigit(text[i + 1])))
                {
                    int start = i++;
                    while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.' || text[i] == 'e' || text[i] == 'E')) i++;
                    tokens.Add(new Token(TokenKind.Number, text[start..i]));
                    continue;
                }

                if (char.IsLetter(c) || c == '_' || c == '@')
                {
                    int start = i++;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '.' or '@')) i++;
                    tokens.Add(new Token(TokenKind.Word, text[start..i]));
                    continue;
                }

                string two = i + 1 < text.Length ? text.Substring(i, 2) : string.Empty;

                if (two is "==" or "!=" or "<>" or "<=" or ">=" or "&&" or "||")
                {
                    tokens.Add(new Token(TokenKind.Symbol, two));
                    i += 2;
                    continue;
                }

                if (c == '[' && i + 2 < text.Length && text[i + 2] == ']')
                {
                    tokens.Add(new Token(TokenKind.Symbol, text.Substring(i, 3).ToLowerInvariant()));
                    i += 3;
                    continue;
                }

                tokens.Add(new Token(TokenKind.Symbol, c.ToString()));
                i++;
            }

            tokens.Add(new Token(TokenKind.End, string.Empty));
            return tokens;
        }

        private abstract class Node
        {
            public abstract bool Test(object item);
        }

        private sealed class Constant : Node
        {
            private readonly bool value;
            public Constant(bool value) => this.value = value;
            public override bool Test(object item) => value;
        }

        private sealed class Not : Node
        {
            private readonly Node inner;
            public Not(Node inner) => this.inner = inner;
            public override bool Test(object item) => !inner.Test(item);
        }

        private sealed class Logical : Node
        {
            private readonly Node left, right;
            private readonly bool and;

            public Logical(Node left, Node right, bool and)
            {
                this.left = left;
                this.right = right;
                this.and = and;
            }

            public override bool Test(object item) => and ? left.Test(item) && right.Test(item) : left.Test(item) || right.Test(item);
        }

        private enum Quantifier
        {
            Any,
            All,
            None,
        }

        private abstract class Operand
        {
            public abstract IEnumerable<object?> Values(object item);
            public virtual bool IsCollection => false;
        }

        private sealed class Literal : Operand
        {
            public readonly object? Value;
            public Literal(object? value) => Value = value;
            public override IEnumerable<object?> Values(object item) => new[] { Value };
        }

        private sealed class PathOperand : Operand
        {
            private readonly string[] parts;
            private bool collection;

            public PathOperand(string path)
            {
                parts = path.Split('.');
            }

            public override bool IsCollection => collection;

            public override IEnumerable<object?> Values(object item)
            {
                IEnumerable<object?> current = new[] { (object?)item };

                foreach (string part in parts)
                {
                    if (part == "@count" || part == "@size")
                    {
                        current = current.Select(v => (object?)count(v));
                        continue;
                    }

                    var next = new List<object?>();

                    foreach (var value in current)
                    {
                        if (value == null)
                        {
                            next.Add(null);
                            continue;
                        }

                        var property = value.GetType().GetProperty(part, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (property == null) throw new FormatException($"'{value.GetType().Name}' has no property '{part}'.");

                        var result = property.GetValue(value);
                        int index = Array.IndexOf(parts, part);
                        bool expand = index < parts.Length - 1 && parts[index + 1] is not ("@count" or "@size");

                        // A path through a list yields every element; the comparison then applies its quantifier.
                        if (expand && result is IEnumerable list && result is not string && result is not byte[])
                        {
                            collection = true;
                            foreach (var element in list) next.Add(element);
                        }
                        else
                            next.Add(result);
                    }

                    current = next;
                }

                return current;
            }

            private static int count(object? value) => value switch
            {
                null => 0,
                ICollection c => c.Count,
                IEnumerable e => e.Cast<object>().Count(),
                _ => 1,
            };
        }

        private sealed class InList : Operand
        {
            public readonly object?[] Items;
            public InList(object?[] items) => Items = items;
            public override IEnumerable<object?> Values(object item) => Items;
            public override bool IsCollection => true;
        }

        private sealed class Comparison : Node
        {
            private readonly Operand left, right;
            private readonly string op;
            private readonly bool caseInsensitive;
            private readonly Quantifier quantifier;

            public Comparison(Operand left, string op, Operand right, bool caseInsensitive, Quantifier quantifier)
            {
                this.left = left;
                this.op = op;
                this.right = right;
                this.caseInsensitive = caseInsensitive;
                this.quantifier = quantifier;
            }

            public override bool Test(object item)
            {
                var leftValues = left.Values(item).ToList();

                if (op == "IN")
                {
                    var options = right.Values(item).ToList();
                    return quantify(leftValues, l => options.Any(r => compare(l, "==", r)));
                }

                var rightValues = right.Values(item).ToList();
                return quantify(leftValues, l => rightValues.Any(r => compare(l, op, r)));
            }

            private bool quantify(List<object?> values, Func<object?, bool> test) => quantifier switch
            {
                Quantifier.All => values.All(test),
                Quantifier.None => !values.Any(test),
                _ => values.Any(test),
            };

            private bool compare(object? a, string op, object? b)
            {
                if (a == null || b == null)
                {
                    bool bothNull = a == null && b == null;
                    return op switch
                    {
                        "==" => bothNull,
                        "!=" => !bothNull,
                        _ => false,
                    };
                }

                if (a is string sa && b is string sb)
                {
                    var comparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

                    return op switch
                    {
                        "==" => string.Equals(sa, sb, comparison),
                        "!=" => !string.Equals(sa, sb, comparison),
                        "CONTAINS" => sa.Contains(sb, comparison),
                        "BEGINSWITH" => sa.StartsWith(sb, comparison),
                        "ENDSWITH" => sa.EndsWith(sb, comparison),
                        "LIKE" => like(sa, sb, caseInsensitive),
                        _ => order(string.Compare(sa, sb, comparison), op),
                    };
                }

                if (isNumber(a) && isNumber(b))
                {
                    double da = Convert.ToDouble(a, CultureInfo.InvariantCulture);
                    double db = Convert.ToDouble(b, CultureInfo.InvariantCulture);
                    return order(da.CompareTo(db), op);
                }

                if (a is DateTimeOffset dta && b is DateTimeOffset dtb)
                    return order(dta.CompareTo(dtb), op);

                if (a is Guid ga && b is string gs && Guid.TryParse(gs, out var parsed))
                    b = parsed;

                bool equal = a is RealmObjectBase || b is RealmObjectBase ? ReferenceEquals(a, b) : a.Equals(b);

                return op switch
                {
                    "==" => equal,
                    "!=" => !equal,
                    _ => a is IComparable comparable && a.GetType() == b.GetType() && order(comparable.CompareTo(b), op),
                };
            }

            private static bool order(int c, string op) => op switch
            {
                "==" => c == 0,
                "!=" => c != 0,
                "<" => c < 0,
                "<=" => c <= 0,
                ">" => c > 0,
                ">=" => c >= 0,
                _ => throw new FormatException($"Unsupported operator {op}."),
            };

            private static bool isNumber(object value) => value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal || value.GetType().IsEnum;

            private static bool like(string value, string pattern, bool ignoreCase)
            {
                string regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                return System.Text.RegularExpressions.Regex.IsMatch(value, regex, ignoreCase ? System.Text.RegularExpressions.RegexOptions.IgnoreCase : default);
            }
        }

        private sealed class Parser
        {
            private readonly List<Token> tokens;
            private readonly object?[] arguments;
            private int position;

            public Parser(List<Token> tokens, object?[] arguments)
            {
                this.tokens = tokens;
                this.arguments = arguments;
            }

            private Token peek => tokens[position];

            private Token next() => tokens[position++];

            private bool word(string expected) => peek.Kind == TokenKind.Word && string.Equals(peek.Text, expected, StringComparison.OrdinalIgnoreCase);

            private bool symbol(string expected) => peek.Kind == TokenKind.Symbol && peek.Text == expected;

            public void ExpectEnd()
            {
                if (peek.Kind != TokenKind.End)
                    throw new FormatException($"Unexpected '{peek.Text}' in query.");
            }

            public Node ParseExpression()
            {
                var left = parseAnd();

                while (symbol("||") || word("OR"))
                {
                    next();
                    left = new Logical(left, parseAnd(), false);
                }

                return left;
            }

            private Node parseAnd()
            {
                var left = parseUnary();

                while (symbol("&&") || word("AND"))
                {
                    next();
                    left = new Logical(left, parseUnary(), true);
                }

                return left;
            }

            private Node parseUnary()
            {
                if (symbol("!") || word("NOT"))
                {
                    next();
                    return new Not(parseUnary());
                }

                if (symbol("("))
                {
                    next();
                    var inner = ParseExpression();
                    if (!symbol(")")) throw new FormatException("Expected ')' in query.");
                    next();
                    return inner;
                }

                if (word("TRUEPREDICATE"))
                {
                    next();
                    return new Constant(true);
                }

                if (word("FALSEPREDICATE"))
                {
                    next();
                    return new Constant(false);
                }

                return parseComparison();
            }

            private Node parseComparison()
            {
                var quantifier = Quantifier.Any;

                if (word("ANY") || word("SOME"))
                    next();
                else if (word("ALL"))
                {
                    next();
                    quantifier = Quantifier.All;
                }
                else if (word("NONE"))
                {
                    next();
                    quantifier = Quantifier.None;
                }

                var left = parseOperand();
                string op = parseOperator();
                bool caseInsensitive = false;

                if (symbol("[c]") || symbol("[d]"))
                {
                    caseInsensitive = next().Text == "[c]";
                    if (symbol("[c]") || symbol("[d]")) caseInsensitive |= next().Text == "[c]";
                }

                Operand right = op == "IN" ? parseList() : parseOperand();
                return new Comparison(left, op, right, caseInsensitive, quantifier);
            }

            private string parseOperator()
            {
                var token = next();

                if (token.Kind == TokenKind.Symbol)
                {
                    return token.Text switch
                    {
                        "=" or "==" => "==",
                        "!=" or "<>" => "!=",
                        "<" or "<=" or ">" or ">=" => token.Text,
                        _ => throw new FormatException($"Unexpected '{token.Text}' in query."),
                    };
                }

                if (token.Kind == TokenKind.Word)
                {
                    string upper = token.Text.ToUpperInvariant();
                    if (upper is "IN" or "CONTAINS" or "BEGINSWITH" or "ENDSWITH" or "LIKE") return upper;
                }

                throw new FormatException($"Expected an operator, found '{token.Text}'.");
            }

            private Operand parseList()
            {
                if (peek.Kind == TokenKind.Argument)
                {
                    var value = arguments[int.Parse(next().Text, CultureInfo.InvariantCulture)];
                    return new InList(value is IEnumerable e and not string ? e.Cast<object?>().ToArray() : new[] { value });
                }

                if (!symbol("{")) throw new FormatException("Expected '{' after IN.");
                next();

                var items = new List<object?>();

                while (!symbol("}"))
                {
                    var operand = parseOperand();
                    items.Add(operand is Literal literal ? literal.Value : throw new FormatException("IN lists may only hold values."));
                    if (symbol(",")) next();
                }

                next();
                return new InList(items.ToArray());
            }

            private Operand parseOperand()
            {
                var token = next();

                switch (token.Kind)
                {
                    case TokenKind.Argument:
                        return new Literal(arguments[int.Parse(token.Text, CultureInfo.InvariantCulture)]);

                    case TokenKind.String:
                        return new Literal(token.Text);

                    case TokenKind.Number:
                        return token.Text.Contains('.') || token.Text.Contains('e') || token.Text.Contains('E')
                            ? new Literal(double.Parse(token.Text, CultureInfo.InvariantCulture))
                            : new Literal(long.Parse(token.Text, CultureInfo.InvariantCulture));

                    case TokenKind.Word:
                        switch (token.Text.ToLowerInvariant())
                        {
                            case "true": return new Literal(true);
                            case "false": return new Literal(false);
                            case "null":
                            case "nil": return new Literal(null);
                        }

                        return new PathOperand(token.Text);
                }

                throw new FormatException($"Unexpected '{token.Text}' in query.");
            }
        }
    }
}

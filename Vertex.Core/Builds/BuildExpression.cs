// Copyright 2026 Entex Interactive

using System.Globalization;
using System.Text;

namespace Vertex.Core.Builds
{
    /// <summary>
    /// How a job or step went so far, for the status functions in <c>if:</c> conditions: <c>success()</c>,
    /// <c>failure()</c>, <c>cancelled()</c> and <c>always()</c>.
    /// </summary>
    /// <param name="Failed">Something before failed: a job this one needs, or an earlier step.</param>
    /// <param name="Cancelled">The build was cancelled.</param>
    public readonly record struct BuildStatus(bool Failed, bool Cancelled)
    {
        public static BuildStatus Succeeded => new(false, false);
    }

    /// <summary>
    /// The <c>${{ }}</c> expressions of build definitions, the same shape as GitHub Actions': contexts
    /// (<c>options.config</c>, <c>matrix.platform</c>, <c>vx.branch</c>), string, number and boolean literals,
    /// <c>== != &amp;&amp; || !</c>, parentheses, and the functions <c>success() failure() cancelled() always()
    /// contains(a, b) startsWith(a, b) endsWith(a, b)</c>.
    /// </summary>
    /// <remarks>
    /// Every value is a string, a number, a boolean or null. Strings compare ignoring case. In a condition, null,
    /// false, 0, "" and the strings "false" and "0" are false, so a bool option (whose value is the string "false")
    /// works as written: <c>if: options.deploy</c>. A condition that calls none of the status functions only runs after
    /// success, as on GitHub: <c>if: options.deploy</c> means <c>success() &amp;&amp; options.deploy</c>.
    /// </remarks>
    public sealed class BuildExpression
    {
        private static readonly string[] StatusFunctions = ["success", "failure", "cancelled", "always"];
        private static readonly string[] Functions = ["success", "failure", "cancelled", "always", "contains", "startswith", "endswith"];

        private readonly Node _root;

        private BuildExpression(string text, Node root)
        {
            Text = text;
            _root = root;
        }

        /// <summary>The expression as written, without <c>${{ }}</c>.</summary>
        public string Text { get; }

        /// <summary>True when the expression calls a status function, so it decides for itself whether to run after a failure.</summary>
        public bool UsesStatus => _root.Any(n => n is Call call && StatusFunctions.Contains(call.Name));

        /// <summary>Every context path the expression reads, e.g. <c>options.config</c>.</summary>
        public IEnumerable<string> Paths => _root.Flatten().OfType<Path>().Select(p => p.Name);

        /// <summary>
        /// Parses an expression, with or without the <c>${{ }}</c> around it (conditions may leave it out).
        /// </summary>
        /// <exception cref="FormatException">The expression isn't valid; the message says where.</exception>
        public static BuildExpression Parse(string text)
        {
            string body = text.Trim();
            if (body.StartsWith("${{", StringComparison.Ordinal) && body.EndsWith("}}", StringComparison.Ordinal) && body.IndexOf("${{", 3, StringComparison.Ordinal) < 0)
                body = body[3..^2].Trim();

            Parser parser = new(body);
            Node root = parser.ParseAll();
            return new BuildExpression(body, root);
        }

        /// <summary>
        /// Evaluates the expression to a value.
        /// </summary>
        /// <param name="lookup">The value of a context path such as <c>options.config</c>, or null when it has none.</param>
        public object? Evaluate(Func<string, string?> lookup, BuildStatus status = default)
        {
            return _root.Evaluate(new Scope(lookup, status));
        }

        /// <summary>
        /// Evaluates the expression as an <c>if:</c> condition, adding the implicit <c>success()</c> when it calls no
        /// status function.
        /// </summary>
        public bool IsTrue(Func<string, string?> lookup, BuildStatus status)
        {
            if (!UsesStatus && (status.Failed || status.Cancelled)) return false;
            return Truthy(Evaluate(lookup, status));
        }

        /// <summary>
        /// The condition a job or step without <c>if:</c> has: run when nothing before failed and the build wasn't
        /// cancelled.
        /// </summary>
        public static bool Default(BuildStatus status)
        {
            return !status.Failed && !status.Cancelled;
        }

        /// <summary>
        /// Replaces every <c>${{ expression }}</c> in <paramref name="text"/> with its value.
        /// </summary>
        /// <exception cref="FormatException">An expression isn't valid.</exception>
        public static string Interpolate(string text, Func<string, string?> lookup)
        {
            if (!text.Contains("${{", StringComparison.Ordinal)) return text;

            StringBuilder result = new(text.Length);
            int position = 0;
            foreach ((int start, int end, string expression) in Find(text))
            {
                result.Append(text, position, start - position);
                result.Append(ToText(Parse(expression).Evaluate(lookup)));
                position = end;
            }

            result.Append(text, position, text.Length - position);
            return result.ToString();
        }

        /// <summary>
        /// Every <c>${{ }}</c> in a text, as (start, end after the closing braces, expression inside).
        /// </summary>
        /// <exception cref="FormatException">A <c>${{</c> is never closed.</exception>
        public static IEnumerable<(int Start, int End, string Expression)> Find(string text)
        {
            int position = 0;
            while (true)
            {
                int start = text.IndexOf("${{", position, StringComparison.Ordinal);
                if (start < 0) yield break;

                int close = FindClose(text, start + 3);
                if (close < 0) throw new FormatException($"'${{{{' at character {start + 1} is never closed with '}}}}'.");
                yield return (start, close + 2, text[(start + 3)..close].Trim());
                position = close + 2;
            }
        }

        /// <summary>
        /// The closing <c>}}</c> of an expression, skipping any inside string literals.
        /// </summary>
        private static int FindClose(string text, int from)
        {
            bool quoted = false;
            for (int i = from; i < text.Length; i++)
            {
                if (text[i] == '\'')
                {
                    // '' inside a string is an escaped quote.
                    if (quoted && i + 1 < text.Length && text[i + 1] == '\'') i++;
                    else quoted = !quoted;
                }
                else if (!quoted && text[i] == '}' && i + 1 < text.Length && text[i + 1] == '}')
                {
                    return i;
                }
            }

            return -1;
        }

        public static bool Truthy(object? value)
        {
            return value switch
            {
                null => false,
                bool b => b,
                double d => d != 0 && !double.IsNaN(d),
                string s => s.Length > 0 && !s.Equals("false", StringComparison.OrdinalIgnoreCase) && s != "0",
                _ => true
            };
        }

        public static string ToText(object? value)
        {
            return value switch
            {
                null => string.Empty,
                bool b => b ? "true" : "false",
                double d => d.ToString(CultureInfo.InvariantCulture),
                _ => value.ToString() ?? string.Empty
            };
        }

        private static bool LooseEquals(object? left, object? right)
        {
            if (left is null || right is null) return left is null && right is null;
            if (left is bool || right is bool) return Truthy(left) == Truthy(right) && (IsBoolean(left) && IsBoolean(right));
            if (left is double l && right is double r) return l.Equals(r);
            if (left is double || right is double)
            {
                double? a = AsNumber(left), b = AsNumber(right);
                return a is not null && b is not null && a.Value.Equals(b.Value);
            }

            return string.Equals(ToText(left), ToText(right), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsBoolean(object value)
        {
            return value is bool || (value is string s && (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("false", StringComparison.OrdinalIgnoreCase)));
        }

        private static double? AsNumber(object value)
        {
            return value switch
            {
                double d => d,
                string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
                _ => null
            };
        }

        private sealed record Scope(Func<string, string?> Lookup, BuildStatus Status);

        private abstract class Node
        {
            public abstract object? Evaluate(Scope scope);

            public virtual IEnumerable<Node> Children => [];

            public IEnumerable<Node> Flatten()
            {
                yield return this;
                foreach (Node child in Children)
                foreach (Node node in child.Flatten())
                    yield return node;
            }

            public bool Any(Func<Node, bool> predicate)
            {
                return Flatten().Any(predicate);
            }
        }

        private sealed class Literal(object? value) : Node
        {
            public override object? Evaluate(Scope scope)
            {
                return value;
            }
        }

        private sealed class Path(string name) : Node
        {
            public string Name { get; } = name;

            public override object? Evaluate(Scope scope)
            {
                return scope.Lookup(Name);
            }
        }

        private sealed class Not(Node operand) : Node
        {
            public override IEnumerable<Node> Children => [operand];

            public override object? Evaluate(Scope scope)
            {
                return !Truthy(operand.Evaluate(scope));
            }
        }

        private sealed class Binary(string op, Node left, Node right) : Node
        {
            public override IEnumerable<Node> Children => [left, right];

            public override object? Evaluate(Scope scope)
            {
                switch (op)
                {
                    case "&&":
                    {
                        object? value = left.Evaluate(scope);
                        return Truthy(value) ? right.Evaluate(scope) : value;
                    }
                    case "||":
                    {
                        object? value = left.Evaluate(scope);
                        return Truthy(value) ? value : right.Evaluate(scope);
                    }
                    case "==":
                        return LooseEquals(left.Evaluate(scope), right.Evaluate(scope));
                    default:
                        return !LooseEquals(left.Evaluate(scope), right.Evaluate(scope));
                }
            }
        }

        private sealed class Call(string name, IReadOnlyList<Node> arguments) : Node
        {
            public string Name { get; } = name;

            public override IEnumerable<Node> Children => arguments;

            public override object? Evaluate(Scope scope)
            {
                switch (Name)
                {
                    case "success":
                        return !scope.Status.Failed && !scope.Status.Cancelled;
                    case "failure":
                        return scope.Status.Failed && !scope.Status.Cancelled;
                    case "cancelled":
                        return scope.Status.Cancelled;
                    case "always":
                        return true;
                }

                string a = ToText(arguments[0].Evaluate(scope));
                string b = ToText(arguments[1].Evaluate(scope));
                return Name switch
                {
                    "contains" => a.Contains(b, StringComparison.OrdinalIgnoreCase),
                    "startswith" => a.StartsWith(b, StringComparison.OrdinalIgnoreCase),
                    _ => a.EndsWith(b, StringComparison.OrdinalIgnoreCase)
                };
            }
        }

        /// <summary>
        /// Recursive descent over: or := and ('||' and)*; and := eq ('&amp;&amp;' eq)*; eq := unary (('=='|'!=') unary)*;
        /// unary := '!' unary | primary; primary := literal | '(' or ')' | name '(' args ')' | name ('.' name)*.
        /// </summary>
        private sealed class Parser(string text)
        {
            private int _position;

            public Node ParseAll()
            {
                if (text.Trim().Length == 0) throw new FormatException("The expression is empty.");
                Node node = ParseOr();
                SkipSpace();
                if (_position < text.Length) throw Error($"unexpected '{text[_position]}'");
                return node;
            }

            private Node ParseOr()
            {
                Node left = ParseAnd();
                while (Accept("||")) left = new Binary("||", left, ParseAnd());
                return left;
            }

            private Node ParseAnd()
            {
                Node left = ParseEquality();
                while (Accept("&&")) left = new Binary("&&", left, ParseEquality());
                return left;
            }

            private Node ParseEquality()
            {
                Node left = ParseUnary();
                while (true)
                {
                    if (Accept("==")) left = new Binary("==", left, ParseUnary());
                    else if (Accept("!=")) left = new Binary("!=", left, ParseUnary());
                    else return left;
                }
            }

            private Node ParseUnary()
            {
                SkipSpace();
                if (_position < text.Length && text[_position] == '!' && !Peek("!="))
                {
                    _position++;
                    return new Not(ParseUnary());
                }

                return ParsePrimary();
            }

            private Node ParsePrimary()
            {
                SkipSpace();
                if (_position >= text.Length) throw Error("the expression ends too soon");

                char c = text[_position];
                if (c == '(')
                {
                    _position++;
                    Node inner = ParseOr();
                    if (!Accept(")")) throw Error("missing ')'");
                    return inner;
                }

                if (c == '\'') return new Literal(ReadString());
                if (char.IsDigit(c) || (c == '-' && _position + 1 < text.Length && char.IsDigit(text[_position + 1]))) return new Literal(ReadNumber());
                if (!IsNameStart(c)) throw Error($"unexpected '{c}'");

                string name = ReadName();
                SkipSpace();
                if (_position < text.Length && text[_position] == '(')
                {
                    _position++;
                    string function = name.ToLowerInvariant();
                    if (!Functions.Contains(function))
                        throw Error($"there's no function '{name}' (use success(), failure(), cancelled(), always(), contains(), startsWith() or endsWith())");

                    List<Node> arguments = new();
                    SkipSpace();
                    if (!Accept(")"))
                    {
                        do arguments.Add(ParseOr());
                        while (Accept(","));
                        if (!Accept(")")) throw Error("missing ')'");
                    }

                    int expected = StatusFunctions.Contains(function) ? 0 : 2;
                    if (arguments.Count != expected) throw Error($"{name}() takes {(expected == 0 ? "no arguments" : "two arguments")}");
                    return new Call(function, arguments);
                }

                switch (name.ToLowerInvariant())
                {
                    case "true":
                        return new Literal(true);
                    case "false":
                        return new Literal(false);
                    case "null":
                        return new Literal(null);
                }

                StringBuilder path = new(name);
                while (_position < text.Length && text[_position] == '.')
                {
                    _position++;
                    if (_position >= text.Length || !IsNameStart(text[_position])) throw Error($"'{path}.' needs a name after the dot");
                    path.Append('.').Append(ReadName());
                }

                if (!path.ToString().Contains('.')) throw Error($"'{name}' isn't a value: write options.{name}, matrix.{name} or vx.{name}, or quote text as '{name}'");
                return new Path(path.ToString());
            }

            private string ReadString()
            {
                StringBuilder value = new();
                _position++;
                while (true)
                {
                    if (_position >= text.Length) throw Error("a string is never closed with '");
                    char c = text[_position++];
                    if (c == '\'')
                    {
                        if (_position < text.Length && text[_position] == '\'')
                        {
                            value.Append('\'');
                            _position++;
                            continue;
                        }

                        return value.ToString();
                    }

                    value.Append(c);
                }
            }

            private double ReadNumber()
            {
                int start = _position;
                if (text[_position] == '-') _position++;
                while (_position < text.Length && (char.IsDigit(text[_position]) || text[_position] == '.')) _position++;
                string number = text[start.._position];
                return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : throw Error($"'{number}' isn't a number");
            }

            private string ReadName()
            {
                int start = _position;
                while (_position < text.Length && (char.IsLetterOrDigit(text[_position]) || text[_position] is '_' or '-')) _position++;
                return text[start.._position];
            }

            private static bool IsNameStart(char c)
            {
                return char.IsLetter(c) || c == '_';
            }

            private bool Accept(string token)
            {
                SkipSpace();
                if (!Peek(token)) return false;
                _position += token.Length;
                return true;
            }

            private bool Peek(string token)
            {
                return string.CompareOrdinal(text, _position, token, 0, token.Length) == 0;
            }

            private void SkipSpace()
            {
                while (_position < text.Length && char.IsWhiteSpace(text[_position])) _position++;
            }

            private FormatException Error(string message)
            {
                return new FormatException($"In '{text}': {message}.");
            }
        }
    }
}

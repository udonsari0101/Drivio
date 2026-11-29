using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Drivio.Core.Providers;

/// <summary>
/// A parsed condition over the values of a form, as used by <see cref="ProviderField.VisibleWhen"/>,
/// <see cref="ProviderField.EnabledWhen"/>, <see cref="ProviderField.RequiredWhen"/>,
/// <see cref="ProviderField.ManualEntryWhen"/> and <see cref="ConditionalDefault.When"/>.
/// Immutable and thread-safe; parsing and evaluation are pure.
/// </summary>
/// <remarks>
/// <para><b>Grammar</b> (white space between tokens is ignored):</para>
/// <code>
/// condition  := or
/// or         := and { '|' and }
/// and        := primary { '&amp;' primary }
/// primary    := '(' or ')' | comparison
/// comparison := key ( '=' | '!=' ) [ value ]
/// key        := one or more of: letter, digit, '.', '_', '-'
/// value      := bare | quoted
/// bare       := any run of characters without '&amp;', '|', '(', ')', '=', '!' and the quote; trimmed
/// quoted     := "'" any characters, a quote written twice "'"
/// </code>
/// <para><b>Meaning.</b></para>
/// <list type="bullet">
/// <item><description><c>key=value</c> holds when the current value of <c>key</c> equals <c>value</c>; <c>key!=value</c> when it does not.</description></item>
/// <item><description>Values are compared after trimming white space, ordinally and without regard to letter case, so <c>secure=true</c> matches "True".</description></item>
/// <item><description>A key that has no value counts as the empty string. <c>key=</c> therefore means "not set" and <c>key!=</c> means "set".</description></item>
/// <item><description><c>&amp;</c> (and) binds tighter than <c>|</c> (or); parentheses group.</description></item>
/// <item><description>A <c>null</c>, empty or all-white-space condition is always satisfied.</description></item>
/// </list>
/// <para><b>Examples.</b> <c>anonymous!=true</c>; <c>secure=true&amp;ftpExplicit=false</c>; <c>location=folder</c>; <c>keyFile=</c>; <c>(azKind=blob|azKind=file)&amp;azAccount!=</c>.</para>
/// </remarks>
public sealed class FieldCondition
{
    private readonly Node _root;
    private readonly string[] _keys;

    private FieldCondition(Node root)
    {
        _root = root;
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        root.CollectKeys(keys);
        _keys = [.. keys];
    }

    /// <summary>The condition that is always satisfied; the result of parsing an empty text.</summary>
    public static FieldCondition Always { get; } = new(ConstantNode.True);

    /// <summary>The distinct field keys the condition reads, in ordinal order. The form re-evaluates a condition when one of them changes.</summary>
    public IReadOnlyList<string> Keys => _keys;

    /// <summary><c>true</c> for <see cref="Always"/>.</summary>
    public bool IsAlways => ReferenceEquals(_root, ConstantNode.True);

    /// <summary>Parses a condition.</summary>
    /// <param name="text">The condition text; <c>null</c>, empty or white space gives <see cref="Always"/>.</param>
    /// <exception cref="FormatException">The text does not follow the grammar. The message names the position.</exception>
    public static FieldCondition Parse(string? text)
    {
        if (!TryParse(text, out FieldCondition? condition, out string? error))
        {
            throw new FormatException(error);
        }

        return condition;
    }

    /// <summary>Parses a condition without throwing.</summary>
    /// <param name="text">The condition text; <c>null</c>, empty or white space gives <see cref="Always"/>.</param>
    /// <param name="condition">The parsed condition on success.</param>
    /// <param name="error">An English description of the first syntax error, with its zero-based position, on failure.</param>
    /// <returns><c>true</c> when the text follows the grammar.</returns>
    public static bool TryParse(string? text, [NotNullWhen(true)] out FieldCondition? condition, [NotNullWhen(false)] out string? error)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            condition = Always;
            error = null;
            return true;
        }

        var parser = new Parser(text);
        Node? root = parser.ParseAll();
        if (root is null)
        {
            condition = null;
            error = parser.Error ?? "Invalid condition.";
            return false;
        }

        condition = new FieldCondition(root);
        error = null;
        return true;
    }

    /// <summary>Evaluates the condition against a value lookup.</summary>
    /// <param name="lookup">Returns the current value of a field key, or <c>null</c> when it has none.</param>
    public bool Evaluate(Func<string, string?> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        return _root.Evaluate(lookup);
    }

    /// <summary>Evaluates the condition against a dictionary of values; missing keys count as empty.</summary>
    public bool Evaluate(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return _root.Evaluate(key => values.TryGetValue(key, out string? value) ? value : null);
    }

    /// <summary>
    /// Parses and evaluates in one step. Convenient for single checks; code that evaluates the same condition
    /// repeatedly keeps the parsed instance.
    /// </summary>
    /// <param name="condition">The condition text; <c>null</c> or empty is always satisfied.</param>
    /// <param name="values">Current values keyed by field key; missing keys count as empty.</param>
    /// <exception cref="FormatException">The text does not follow the grammar.</exception>
    public static bool IsSatisfied(string? condition, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return string.IsNullOrWhiteSpace(condition) || Parse(condition).Evaluate(values);
    }

    /// <summary>The condition in canonical form: no white space, values quoted only where needed, parentheses only where needed. Parsing the result gives an equivalent condition.</summary>
    public override string ToString()
    {
        var builder = new StringBuilder();
        _root.Write(builder, parentPrecedence: 0);
        return builder.ToString();
    }

    private static bool IsKeyChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-';

    private static bool IsBareValueChar(char c) => c is not ('&' or '|' or '(' or ')' or '=' or '!' or '\'');

    private abstract class Node
    {
        public abstract bool Evaluate(Func<string, string?> lookup);

        public abstract void CollectKeys(ISet<string> keys);

        public abstract void Write(StringBuilder builder, int parentPrecedence);
    }

    private sealed class ConstantNode : Node
    {
        public static readonly ConstantNode True = new();

        public override bool Evaluate(Func<string, string?> lookup) => true;

        public override void CollectKeys(ISet<string> keys)
        {
        }

        public override void Write(StringBuilder builder, int parentPrecedence)
        {
        }
    }

    private sealed class ComparisonNode(string key, string value, bool negated) : Node
    {
        public override bool Evaluate(Func<string, string?> lookup)
        {
            string actual = lookup(key)?.Trim() ?? string.Empty;
            bool equal = string.Equals(actual, value, StringComparison.OrdinalIgnoreCase);
            return equal != negated;
        }

        public override void CollectKeys(ISet<string> keys) => keys.Add(key);

        public override void Write(StringBuilder builder, int parentPrecedence)
        {
            builder.Append(key).Append(negated ? "!=" : "=");
            bool bare = value.Length == 0 || (value.All(IsBareValueChar) && value == value.Trim());
            if (bare)
            {
                builder.Append(value);
            }
            else
            {
                builder.Append('\'').Append(value.Replace("'", "''", StringComparison.Ordinal)).Append('\'');
            }
        }
    }

    private sealed class GroupNode(IReadOnlyList<Node> operands, bool isAnd) : Node
    {
        public override bool Evaluate(Func<string, string?> lookup)
        {
            foreach (Node operand in operands)
            {
                bool result = operand.Evaluate(lookup);
                if (isAnd && !result)
                {
                    return false;
                }

                if (!isAnd && result)
                {
                    return true;
                }
            }

            return isAnd;
        }

        public override void CollectKeys(ISet<string> keys)
        {
            foreach (Node operand in operands)
            {
                operand.CollectKeys(keys);
            }
        }

        public override void Write(StringBuilder builder, int parentPrecedence)
        {
            int precedence = isAnd ? 2 : 1;
            bool parentheses = precedence < parentPrecedence;
            if (parentheses)
            {
                builder.Append('(');
            }

            for (int i = 0; i < operands.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(isAnd ? '&' : '|');
                }

                operands[i].Write(builder, precedence);
            }

            if (parentheses)
            {
                builder.Append(')');
            }
        }
    }

    private sealed class Parser(string text)
    {
        private const int MaxDepth = 32;
        private int _position;
        private int _depth;

        public string? Error { get; private set; }

        public Node? ParseAll()
        {
            Node? node = ParseOr();
            if (node is null)
            {
                return null;
            }

            SkipWhiteSpace();
            if (_position < text.Length)
            {
                return Fail($"Unexpected '{text[_position]}'");
            }

            return node;
        }

        private Node? ParseOr()
        {
            Node? first = ParseAnd();
            if (first is null)
            {
                return null;
            }

            List<Node>? operands = null;
            while (TryConsume('|'))
            {
                Node? next = ParseAnd();
                if (next is null)
                {
                    return null;
                }

                operands ??= [first];
                operands.Add(next);
            }

            return operands is null ? first : new GroupNode(operands, isAnd: false);
        }

        private Node? ParseAnd()
        {
            Node? first = ParsePrimary();
            if (first is null)
            {
                return null;
            }

            List<Node>? operands = null;
            while (TryConsume('&'))
            {
                Node? next = ParsePrimary();
                if (next is null)
                {
                    return null;
                }

                operands ??= [first];
                operands.Add(next);
            }

            return operands is null ? first : new GroupNode(operands, isAnd: true);
        }

        private Node? ParsePrimary()
        {
            SkipWhiteSpace();
            if (_position >= text.Length)
            {
                return Fail("A comparison is expected");
            }

            if (text[_position] == '(')
            {
                if (++_depth > MaxDepth)
                {
                    return Fail("The condition is nested too deeply");
                }

                _position++;
                Node? inner = ParseOr();
                if (inner is null)
                {
                    return null;
                }

                SkipWhiteSpace();
                if (_position >= text.Length || text[_position] != ')')
                {
                    return Fail("')' is expected");
                }

                _position++;
                _depth--;
                return inner;
            }

            return ParseComparison();
        }

        private Node? ParseComparison()
        {
            int start = _position;
            while (_position < text.Length && IsKeyChar(text[_position]))
            {
                _position++;
            }

            if (_position == start)
            {
                return Fail("A field key is expected");
            }

            string key = text[start.._position];
            SkipWhiteSpace();

            bool negated;
            if (_position < text.Length && text[_position] == '=')
            {
                negated = false;
                _position++;
            }
            else if (_position + 1 < text.Length && text[_position] == '!' && text[_position + 1] == '=')
            {
                negated = true;
                _position += 2;
            }
            else
            {
                return Fail("'=' or '!=' is expected");
            }

            SkipWhiteSpace();
            string? value = _position < text.Length && text[_position] == '\'' ? ParseQuoted() : ParseBare();
            return value is null ? null : new ComparisonNode(key, value, negated);
        }

        private string ParseBare()
        {
            int start = _position;
            while (_position < text.Length && IsBareValueChar(text[_position]))
            {
                _position++;
            }

            return text[start.._position].Trim();
        }

        private string? ParseQuoted()
        {
            var builder = new StringBuilder();
            _position++;
            while (_position < text.Length)
            {
                char c = text[_position++];
                if (c != '\'')
                {
                    builder.Append(c);
                    continue;
                }

                if (_position < text.Length && text[_position] == '\'')
                {
                    builder.Append('\'');
                    _position++;
                    continue;
                }

                return builder.ToString().Trim();
            }

            Fail("The quoted value is not closed");
            return null;
        }

        private bool TryConsume(char expected)
        {
            SkipWhiteSpace();
            if (_position < text.Length && text[_position] == expected)
            {
                _position++;
                return true;
            }

            return false;
        }

        private void SkipWhiteSpace()
        {
            while (_position < text.Length && char.IsWhiteSpace(text[_position]))
            {
                _position++;
            }
        }

        private Node? Fail(string message)
        {
            Error ??= string.Create(CultureInfo.InvariantCulture, $"{message} at position {_position} in condition \"{text}\".");
            return null;
        }
    }
}

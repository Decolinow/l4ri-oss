using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// A parsed hook <c>Condition</c>: a small closed boolean expression over four event fields. See
/// <see cref="HookConditionEvaluator"/> for the grammar.
/// </summary>
public abstract class HookCondition
{
    /// <summary>The condition that matches every event (an empty or whitespace condition).</summary>
    public static HookCondition Always { get; } = new AlwaysCondition();

    /// <summary>Evaluates the condition against <paramref name="event"/>. Never throws.</summary>
    public abstract bool Evaluate(AgentRunEvent @event);

    private sealed class AlwaysCondition : HookCondition
    {
        public override bool Evaluate(AgentRunEvent @event) => true;
    }
}

/// <summary>
/// Parser for hook conditions. The grammar is closed: no scripting, no regular expressions, no access to
/// arbitrary payload fields.
/// <list type="bullet">
/// <item>Fields (case-insensitive): <c>message</c> (<see cref="AgentRunEvent.Message"/>), <c>agent</c>
/// (<see cref="AgentRunEvent.AgentName"/>), <c>type</c> (the event type name) and <c>tool</c> (the tool name when
/// <see cref="AgentRunEvent.Data"/> is a tool payload that carries <c>toolName</c>; empty otherwise).</item>
/// <item>Operators: <c>==</c>, <c>!=</c>, <c>contains</c>, <c>startswith</c>, <c>endswith</c>; ordinal and
/// case-insensitive. The right-hand side is a single- or double-quoted literal; a doubled quote character stands
/// for one quote character, there are no other escapes.</item>
/// <item>Combinators: <c>and</c>, <c>or</c>, <c>not</c> and parentheses. <c>not</c> binds tighter than
/// <c>and</c>, and <c>and</c> tighter than <c>or</c>.</item>
/// <item>Limits: 512 characters, 8 comparisons, parentheses nested 4 deep.</item>
/// </list>
/// Examples: <c>tool == 'search_documents' and message contains 'error'</c>, <c>not (agent == 'billing')</c>.
/// </summary>
public static class HookConditionEvaluator
{
    /// <summary>Longest condition, in characters.</summary>
    public const int MaxLength = 512;
    /// <summary>Most comparisons in one condition.</summary>
    public const int MaxComparisons = 8;
    /// <summary>Deepest nesting of parentheses.</summary>
    public const int MaxDepth = 4;

    /// <summary>
    /// Parses <paramref name="condition"/>. An empty or whitespace condition is valid and matches every event.
    /// Returns <c>false</c> with a non-empty <paramref name="error"/> for anything outside the grammar.
    /// </summary>
    public static bool TryParse(string? condition, out HookCondition? parsed, out string? error)
    {
        if (string.IsNullOrWhiteSpace(condition))
        {
            parsed = HookCondition.Always;
            error = null;
            return true;
        }

        if (condition.Length > MaxLength)
        {
            parsed = null;
            error = $"The condition is longer than {MaxLength} characters.";
            return false;
        }

        try
        {
            var parser = new Parser(condition);
            parsed = parser.ParseAll();
            error = null;
            return true;
        }
        catch (FormatException ex)
        {
            parsed = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Definition-time check: returns <c>null</c> when <paramref name="condition"/> is valid, otherwise the syntax
    /// error. For authoring paths such as the admin API.
    /// </summary>
    public static string? Validate(string? condition)
        => TryParse(condition, out _, out var error) ? null : error;

    // ---------------------------------------------------------------- evaluation

    private enum Field
    {
        Message,
        Agent,
        Type,
        Tool,
    }

    private enum Op
    {
        Equals,
        NotEquals,
        Contains,
        StartsWith,
        EndsWith,
    }

    private abstract class Node : HookCondition;

    private sealed class Comparison(Field field, Op op, string literal) : Node
    {
        public override bool Evaluate(AgentRunEvent @event)
        {
            var actual = Read(field, @event);
            return op switch
            {
                Op.Equals => actual.Equals(literal, StringComparison.OrdinalIgnoreCase),
                Op.NotEquals => !actual.Equals(literal, StringComparison.OrdinalIgnoreCase),
                Op.Contains => actual.Contains(literal, StringComparison.OrdinalIgnoreCase),
                Op.StartsWith => actual.StartsWith(literal, StringComparison.OrdinalIgnoreCase),
                Op.EndsWith => actual.EndsWith(literal, StringComparison.OrdinalIgnoreCase),
                _ => false,
            };
        }
    }

    private sealed class Not(Node operand) : Node
    {
        public override bool Evaluate(AgentRunEvent @event) => !operand.Evaluate(@event);
    }

    private sealed class And(Node left, Node right) : Node
    {
        public override bool Evaluate(AgentRunEvent @event) => left.Evaluate(@event) && right.Evaluate(@event);
    }

    private sealed class Or(Node left, Node right) : Node
    {
        public override bool Evaluate(AgentRunEvent @event) => left.Evaluate(@event) || right.Evaluate(@event);
    }

    private static string Read(Field field, AgentRunEvent @event) => field switch
    {
        Field.Message => @event.Message ?? string.Empty,
        Field.Agent => @event.AgentName ?? string.Empty,
        Field.Type => @event.Type.ToString(),
        Field.Tool => ToolNameOf(@event.Data),
        _ => string.Empty,
    };

    private static readonly ConcurrentDictionary<Type, System.Reflection.PropertyInfo?> ToolNameProperties = new();

    /// <summary>
    /// Reads only the <c>toolName</c> member of a tool payload: a JSON object, a string-keyed dictionary or an object
    /// with a <c>ToolName</c> property (the runtime emits anonymous objects). No other member is ever read.
    /// </summary>
    private static string ToolNameOf(object? data)
    {
        switch (data)
        {
            case null:
                return string.Empty;
            case JsonElement { ValueKind: JsonValueKind.Object } json:
                foreach (var property in json.EnumerateObject())
                {
                    if (property.Name.Equals("toolName", StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind == JsonValueKind.String)
                    {
                        return property.Value.GetString() ?? string.Empty;
                    }
                }

                return string.Empty;
            case JsonElement:
                return string.Empty;
            case IReadOnlyDictionary<string, object?> map:
                foreach (var (key, value) in map)
                {
                    if (key.Equals("toolName", StringComparison.OrdinalIgnoreCase))
                    {
                        return value as string ?? string.Empty;
                    }
                }

                return string.Empty;
            case string:
                return string.Empty;
        }

        var type = data.GetType();
        var info = ToolNameProperties.GetOrAdd(type, static t => t.GetProperty(
            "toolName",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.IgnoreCase));
        return info is { CanRead: true } && info.GetIndexParameters().Length == 0 && info.PropertyType == typeof(string)
            ? info.GetValue(data) as string ?? string.Empty
            : string.Empty;
    }

    // ---------------------------------------------------------------- parsing

    private enum TokenKind
    {
        Identifier,
        Literal,
        EqualsEquals,
        BangEquals,
        OpenParen,
        CloseParen,
        End,
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Position);

    private sealed class Parser
    {
        private readonly List<Token> _tokens;
        private int _index;
        private int _comparisons;
        private int _depth;

        public Parser(string text) => _tokens = Tokenize(text);

        public Node ParseAll()
        {
            var node = ParseOr();
            if (Peek.Kind != TokenKind.End)
            {
                throw Error(Peek, $"unexpected '{Describe(Peek)}'");
            }

            return node;
        }

        private Token Peek => _tokens[_index];

        private Token Next() => _tokens[_index++];

        private bool PeekKeyword(string keyword)
            => Peek.Kind == TokenKind.Identifier && Peek.Text.Equals(keyword, StringComparison.OrdinalIgnoreCase);

        private Node ParseOr()
        {
            var left = ParseAnd();
            while (PeekKeyword("or"))
            {
                Next();
                left = new Or(left, ParseAnd());
            }

            return left;
        }

        private Node ParseAnd()
        {
            var left = ParseNot();
            while (PeekKeyword("and"))
            {
                Next();
                left = new And(left, ParseNot());
            }

            return left;
        }

        private Node ParseNot()
        {
            if (PeekKeyword("not"))
            {
                Next();
                return new Not(ParseNot());
            }

            return ParsePrimary();
        }

        private Node ParsePrimary()
        {
            var token = Peek;
            if (token.Kind == TokenKind.OpenParen)
            {
                Next();
                if (++_depth > MaxDepth)
                {
                    throw Error(token, $"parentheses are nested deeper than {MaxDepth} levels");
                }

                var inner = ParseOr();
                if (Peek.Kind != TokenKind.CloseParen)
                {
                    throw Error(Peek, "expected ')'");
                }

                Next();
                _depth--;
                return inner;
            }

            return ParseComparison();
        }

        private Node ParseComparison()
        {
            var fieldToken = Next();
            if (fieldToken.Kind != TokenKind.Identifier)
            {
                throw Error(fieldToken, $"expected a field name (message, agent, type or tool), found '{Describe(fieldToken)}'");
            }

            var field = fieldToken.Text.ToLowerInvariant() switch
            {
                "message" => Field.Message,
                "agent" => Field.Agent,
                "type" => Field.Type,
                "tool" => Field.Tool,
                _ => throw Error(fieldToken, $"unknown field '{fieldToken.Text}' (expected message, agent, type or tool)"),
            };

            var opToken = Next();
            var op = opToken.Kind switch
            {
                TokenKind.EqualsEquals => Op.Equals,
                TokenKind.BangEquals => Op.NotEquals,
                TokenKind.Identifier => opToken.Text.ToLowerInvariant() switch
                {
                    "contains" => Op.Contains,
                    "startswith" => Op.StartsWith,
                    "endswith" => Op.EndsWith,
                    _ => throw Error(opToken, $"unknown operator '{opToken.Text}'"),
                },
                _ => throw Error(opToken, $"expected an operator (==, !=, contains, startswith or endswith), found '{Describe(opToken)}'"),
            };

            var literal = Next();
            if (literal.Kind != TokenKind.Literal)
            {
                throw Error(literal, $"expected a quoted literal, found '{Describe(literal)}'");
            }

            if (++_comparisons > MaxComparisons)
            {
                throw Error(fieldToken, $"more than {MaxComparisons} comparisons");
            }

            return new Comparison(field, op, literal.Text);
        }

        private static FormatException Error(Token at, string message)
            => new($"Syntax error at position {at.Position + 1}: {message}.");

        private static string Describe(Token token) => token.Kind switch
        {
            TokenKind.End => "end of condition",
            TokenKind.Literal => "literal",
            TokenKind.OpenParen => "(",
            TokenKind.CloseParen => ")",
            TokenKind.EqualsEquals => "==",
            TokenKind.BangEquals => "!=",
            _ => token.Text,
        };

        private static List<Token> Tokenize(string text)
        {
            var tokens = new List<Token>();
            var i = 0;
            while (i < text.Length)
            {
                var c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                if (c == '(')
                {
                    tokens.Add(new Token(TokenKind.OpenParen, "(", i++));
                }
                else if (c == ')')
                {
                    tokens.Add(new Token(TokenKind.CloseParen, ")", i++));
                }
                else if (c == '=' && i + 1 < text.Length && text[i + 1] == '=')
                {
                    tokens.Add(new Token(TokenKind.EqualsEquals, "==", i));
                    i += 2;
                }
                else if (c == '!' && i + 1 < text.Length && text[i + 1] == '=')
                {
                    tokens.Add(new Token(TokenKind.BangEquals, "!=", i));
                    i += 2;
                }
                else if (c is '\'' or '"')
                {
                    var start = i;
                    var builder = new StringBuilder();
                    i++;
                    var closed = false;
                    while (i < text.Length)
                    {
                        if (text[i] == c)
                        {
                            if (i + 1 < text.Length && text[i + 1] == c)
                            {
                                builder.Append(c);
                                i += 2;
                                continue;
                            }

                            closed = true;
                            i++;
                            break;
                        }

                        builder.Append(text[i++]);
                    }

                    if (!closed)
                    {
                        throw new FormatException($"Syntax error at position {start + 1}: unterminated string literal.");
                    }

                    tokens.Add(new Token(TokenKind.Literal, builder.ToString(), start));
                }
                else if (char.IsAsciiLetter(c) || c == '_')
                {
                    var start = i;
                    while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_'))
                    {
                        i++;
                    }

                    tokens.Add(new Token(TokenKind.Identifier, text[start..i], start));
                }
                else
                {
                    throw new FormatException($"Syntax error at position {i + 1}: unexpected character '{c}'.");
                }
            }

            tokens.Add(new Token(TokenKind.End, string.Empty, text.Length));
            return tokens;
        }
    }
}

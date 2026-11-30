using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Observability.Application;

/// <summary>
/// Bounds the <c>tool</c> label of <c>lari.tool.invocations</c>. A tool name comes from the model or from an external server, so it
/// is trimmed, limited to a conservative character set and length, and only the first <see cref="MaxDistinctValues"/> distinct values
/// of a process get a series; every later one is <see cref="Other"/>. A name the model invented (a call rejected as not visible)
/// never takes a slot: it is reported under a value that is already known, or <see cref="Other"/>.
/// </summary>
public sealed class ToolMetricLabels
{
    /// <summary>The label value for tools beyond the cap of distinct values.</summary>
    public const string Other = "other";
    /// <summary>The label value for a missing or blank tool name.</summary>
    public const string Unknown = "unknown";
    /// <summary>Default cap of distinct tool names.</summary>
    public const int DefaultMaxDistinctValues = 100;
    private const int MaxLength = 64;

    private readonly ConcurrentDictionary<string, byte> _known = new(StringComparer.Ordinal);

    /// <summary>Creates the labels; <paramref name="maxDistinctValues"/> is at least 1.</summary>
    public ToolMetricLabels(int maxDistinctValues = DefaultMaxDistinctValues)
    {
        MaxDistinctValues = Math.Max(1, maxDistinctValues);
    }

    /// <summary>The cap of distinct tool names that get their own series.</summary>
    public int MaxDistinctValues { get; }

    /// <summary>Forgets every admitted value (the process-wide set of <c>LariDiagnostics</c> is shared by tests that fill it).</summary>
    internal void Reset() => _known.Clear();

    /// <summary>The label of a tool name; <paramref name="admitNew"/> false never adds a value to the known set.</summary>
    public string Tool(string? name, bool admitNew = true)
    {
        var value = Normalize(name);
        if (_known.ContainsKey(value))
        {
            return value;
        }

        if (!admitNew || _known.Count >= MaxDistinctValues)
        {
            return Other;
        }

        // A race can admit a few values past the cap; the bound is approximate by design, never unbounded.
        _known.TryAdd(value, 0);
        return value;
    }

    /// <summary>Trimmed and limited to letters, digits and <c>. - _ : /</c> (case is kept: tool names are case sensitive); empty becomes <c>unknown</c>.</summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Unknown;
        }

        var trimmed = name.Trim();
        if (trimmed.Length > MaxLength)
        {
            trimmed = trimmed[..MaxLength];
        }

        return string.Create(trimmed.Length, trimmed, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '-' or '_' or ':' or '/' ? c : '_';
            }
        });
    }
}

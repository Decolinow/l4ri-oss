using System.Text;
using System.Text.Json;

namespace Lari.Samples.Common;

/// <summary>
/// Small console helper so every sample prints the same shape: a banner, numbered step headers, fixed-width tables
/// and, with <c>--json</c>, one JSON object of the collected results instead of the human text.
/// Output goes to the supplied writer (the console by default), so a smoke test can capture and assert it.
/// </summary>
public sealed class SampleConsole
{
    private readonly TextWriter _out;
    private readonly SortedDictionary<string, object?> _results = new(StringComparer.Ordinal);
    private int _step;

    /// <summary>Creates a console writing to <paramref name="output"/> (default <see cref="Console.Out"/>).</summary>
    /// <param name="args">The command-line arguments; <c>--json</c> switches to JSON output.</param>
    /// <param name="output">Where text goes; the console when null.</param>
    public SampleConsole(string[]? args = null, TextWriter? output = null)
    {
        _out = output ?? Console.Out;
        Json = args?.Contains("--json", StringComparer.Ordinal) == true;
    }

    /// <summary>True when human text is replaced by one JSON object written by <see cref="WriteResults"/>.</summary>
    public bool Json { get; }

    /// <summary>Prints the title and mode lines. Always the first output of a sample.</summary>
    public void Banner(string title, SampleMode mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(mode);
        Line($"LARI sample: {title}");
        Line($"Mode: {(mode.IsReal ? "real" : "offline")}");
    }

    /// <summary>Prints a numbered step header such as <c>== Step 2: Ask the agent</c>.</summary>
    public void Step(string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        _step++;
        Line();
        Line($"== Step {_step}: {title}");
    }

    /// <summary>Prints one line of human text (suppressed in JSON mode).</summary>
    public void Line(string text = "")
    {
        if (!Json)
        {
            _out.WriteLine(text);
        }
    }

    /// <summary>Records a named value for the JSON output. Keys are written in ordinal order.</summary>
    public void Result(string key, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _results[key] = value;
    }

    /// <summary>Prints a fixed-width table (each column as wide as its widest cell) and records the rows as <paramref name="key"/> for JSON.</summary>
    public void Table(string key, IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);
        var widths = headers.Select(header => header.Length).ToArray();
        foreach (var row in rows)
        {
            for (var i = 0; i < widths.Length && i < row.Count; i++)
            {
                widths[i] = Math.Max(widths[i], row[i].Length);
            }
        }

        Line(FormatRow(headers, widths));
        Line(string.Join("  ", widths.Select(width => new string('-', width))));
        foreach (var row in rows)
        {
            Line(FormatRow(row, widths));
        }

        _results[key] = rows
            .Select(row => headers.Select((header, i) => (header, value: i < row.Count ? row[i] : string.Empty))
                .ToDictionary(pair => pair.header, pair => pair.value))
            .ToList();
    }

    /// <summary>In JSON mode, writes the collected results as one indented JSON object. In text mode it does nothing.</summary>
    public void WriteResults()
    {
        if (Json)
        {
            _out.WriteLine(JsonSerializer.Serialize(_results, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static string FormatRow(IReadOnlyList<string> cells, int[] widths)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < widths.Length; i++)
        {
            if (i > 0)
            {
                builder.Append("  ");
            }

            builder.Append((i < cells.Count ? cells[i] : string.Empty).PadRight(widths[i]));
        }

        return builder.ToString().TrimEnd();
    }
}

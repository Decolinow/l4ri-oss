using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Observability.Logging.Redaction;

/// <summary>
/// Options of the log redaction pipeline, read from <c>Logging:Redaction:*</c>.
/// Redaction is on by default. Turning it off, removing a default pattern or
/// allowing a denied property is an override and requires a written
/// <see cref="Justification"/>.
/// </summary>
public sealed class RedactionOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Logging:Redaction";
    /// <summary>The text that replaces a masked value.</summary>
    public const string RedactedMarker = "[redacted]";
    internal const int MinimumJustificationLength = 10;

    /// <summary>Master switch (<c>Logging:Redaction:Enabled</c>, default true).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Extra property names to mask, added to the built-in deny-list (<c>PropertyDenyList</c>).</summary>
    public IList<string> PropertyDenyList { get; set; } = new List<string>();

    /// <summary>Extra regular expressions to mask in text (<c>PiiPatterns</c>), added to the defaults.</summary>
    public IList<string> PiiPatterns { get; set; } = new List<string>();

    /// <summary>Names of default patterns to switch off (<c>DisabledPatterns</c>); an override.</summary>
    public IList<string> DisabledPatterns { get; set; } = new List<string>();

    /// <summary>Property names exempted from the deny-list (<c>AllowedProperties</c>); an override.</summary>
    public IList<string> AllowedProperties { get; set; } = new List<string>();

    /// <summary>Written reason for every override (<c>Justification</c>).</summary>
    public string? Justification { get; set; }

    /// <summary>True when any default protection is relaxed.</summary>
    public bool HasOverrides => !Enabled || DisabledPatterns.Count > 0 || AllowedProperties.Count > 0;

    /// <summary>Binds the <c>Logging:Redaction</c> section.</summary>
    public static RedactionOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(SectionName);
        var options = new RedactionOptions();

        var enabled = section["Enabled"];
        if (!string.IsNullOrWhiteSpace(enabled))
        {
            if (!bool.TryParse(enabled, out var parsed))
                throw new InvalidOperationException($"{SectionName}:Enabled must be 'true' or 'false'.");
            options.Enabled = parsed;
        }

        options.PropertyDenyList = ReadList(section.GetSection("PropertyDenyList"));
        options.PiiPatterns = ReadList(section.GetSection("PiiPatterns"));
        options.DisabledPatterns = ReadList(section.GetSection("DisabledPatterns"));
        options.AllowedProperties = ReadList(section.GetSection("AllowedProperties"));
        options.Justification = section["Justification"];
        options.Validate();
        return options;
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the offending key; never prints values of patterns or secrets.</summary>
    public void Validate()
    {
        if (HasOverrides && (string.IsNullOrWhiteSpace(Justification) || Justification.Trim().Length < MinimumJustificationLength))
        {
            throw new InvalidOperationException(
                $"{SectionName}:Justification is required (at least {MinimumJustificationLength} characters) " +
                $"when {SectionName}:Enabled is false or {SectionName}:DisabledPatterns / {SectionName}:AllowedProperties are set.");
        }

        foreach (var name in DisabledPatterns)
        {
            if (!RedactionPatterns.IsKnownDefault(name))
            {
                throw new InvalidOperationException(
                    $"{SectionName}:DisabledPatterns contains an unknown pattern name '{name}'. Known names: {string.Join(", ", RedactionPatterns.DefaultNames)}.");
            }
        }

        for (var i = 0; i < PiiPatterns.Count; i++)
        {
            try
            {
                _ = new Regex(PiiPatterns[i], RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                throw new InvalidOperationException($"{SectionName}:PiiPatterns:{i} is not a valid linear-time regular expression.", ex);
            }
        }
    }

    internal static IList<string> ReadList(IConfigurationSection section)
    {
        var values = new List<string>();
        if (!string.IsNullOrWhiteSpace(section.Value))
            values.AddRange(section.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

        foreach (var child in section.GetChildren())
        {
            if (!string.IsNullOrWhiteSpace(child.Value))
                values.Add(child.Value.Trim());
        }

        return values;
    }
}

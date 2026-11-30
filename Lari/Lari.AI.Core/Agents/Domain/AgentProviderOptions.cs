using System.Globalization;
using Lari.AI.Core.Modules.Domain;

namespace Lari.AI.Core.Agents.Domain;

/// <summary>Why an agent provider option was not applied.</summary>
public enum AgentProviderOptionIssueKind
{
    /// <summary>The provider module declares no such parameter (it may have been removed or renamed).</summary>
    Unknown,

    /// <summary>The parameter exists but is not marked agent-overridable, or can never be (secret, endpoint, read-only, untyped).</summary>
    NotOverridable,

    /// <summary>The host pins the value (configuration or environment), so no tenant or agent may change it.</summary>
    HostPinned,

    /// <summary>The value fails the parameter's declared type, range, choices or pattern.</summary>
    Invalid,

    /// <summary>The value would raise a limit above the effective host or tenant value.</summary>
    AboveLimit,

    /// <summary>Too many keys, or a key or value that is too long.</summary>
    TooLarge,
}

/// <summary>One option of an agent that was rejected, clamped or ignored.</summary>
public sealed record AgentProviderOptionIssue(string Key, AgentProviderOptionIssueKind Kind, string Message);

/// <summary>The outcome of <see cref="AgentProviderOptions.Evaluate"/>.</summary>
/// <param name="Applied">The accepted options, keyed by the descriptor's parameter name, with normalised values.</param>
/// <param name="Issues">Everything that was not applied as given.</param>
public sealed record AgentProviderOptionEvaluation(
    IReadOnlyDictionary<string, string> Applied,
    IReadOnlyList<AgentProviderOptionIssue> Issues)
{
    /// <summary>True when nothing had to be rejected or clamped.</summary>
    public bool IsClean => Issues.Count == 0;
}

/// <summary>What <see cref="AgentProviderOptions.Evaluate"/> does with a value above the effective limit.</summary>
public enum AgentProviderCeilingBehavior
{
    /// <summary>Report an <see cref="AgentProviderOptionIssueKind.AboveLimit"/> issue and drop the option (save time).</summary>
    Reject,

    /// <summary>Apply the effective limit instead and report the issue (run time, where the limit may have been lowered since the save).</summary>
    Clamp,
}

/// <summary>
/// The rules for the per-agent provider settings: which module parameters an agent may override, and how a value is checked.
/// One evaluator serves the save validation, the run-time merge and the metadata endpoint, so the three never disagree.
/// </summary>
public static class AgentProviderOptions
{
    /// <summary>Largest number of options one agent may store.</summary>
    public const int MaxOptions = 32;

    /// <summary>Longest option value, in characters.</summary>
    public const int MaxValueLength = 512;

    /// <summary>
    /// True when <paramref name="parameter"/> may be overridden per agent: it is flagged
    /// <see cref="ModuleParameterDefinition.AgentOverridable"/> and is a declared-type, writable, non-secret, non-URL value.
    /// </summary>
    public static bool IsOverridable(ModuleParameterDefinition parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        if (!parameter.AgentOverridable || parameter.IsSecret || parameter.IsReadOnly || !ModuleParameterTypes.IsDeclared(parameter))
        {
            return false;
        }

        return ModuleParameterTypes.Resolve(parameter) is not (ModuleParameterType.Secret or ModuleParameterType.Url);
    }

    /// <summary>The parameters of <paramref name="descriptor"/> an agent may override.</summary>
    public static IReadOnlyList<ModuleParameterDefinition> Overridable(ModuleDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return descriptor.Parameters.Where(IsOverridable).ToArray();
    }

    /// <summary>
    /// Checks <paramref name="overrides"/> against <paramref name="descriptor"/>. An empty value means "not overridden" and is
    /// dropped silently. A key is matched to the descriptor's parameter name without regard to case.
    /// </summary>
    /// <param name="descriptor">The provider module the agent uses.</param>
    /// <param name="overrides">The agent's options; <see langword="null"/> or empty yields an empty result.</param>
    /// <param name="isHostPinned">True for a parameter the host pins; such an option is never applied.</param>
    /// <param name="effective">The effective host or tenant values, used as the ceiling of a ceiling parameter. Optional.</param>
    /// <param name="ceiling">What to do with a value above its ceiling.</param>
    public static AgentProviderOptionEvaluation Evaluate(
        ModuleDescriptor descriptor,
        IReadOnlyDictionary<string, string>? overrides,
        Func<string, bool>? isHostPinned = null,
        IReadOnlyDictionary<string, string>? effective = null,
        AgentProviderCeilingBehavior ceiling = AgentProviderCeilingBehavior.Reject)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var applied = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var issues = new List<AgentProviderOptionIssue>();
        if (overrides is null || overrides.Count == 0)
        {
            return new AgentProviderOptionEvaluation(applied, issues);
        }

        if (overrides.Count > MaxOptions)
        {
            issues.Add(new AgentProviderOptionIssue(
                string.Empty,
                AgentProviderOptionIssueKind.TooLarge,
                $"An agent may set at most {MaxOptions} provider settings."));
            return new AgentProviderOptionEvaluation(applied, issues);
        }

        foreach (var (rawKey, rawValue) in overrides.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var key = rawKey?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                continue;
            }

            if (key.Length == 0 || key.Length > 64 || rawValue.Length > MaxValueLength)
            {
                issues.Add(new AgentProviderOptionIssue(
                    key, AgentProviderOptionIssueKind.TooLarge, $"'{Truncate(key)}' has a key or value that is too long."));
                continue;
            }

            var parameter = descriptor.Parameters.FirstOrDefault(
                candidate => candidate.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (parameter is null)
            {
                issues.Add(new AgentProviderOptionIssue(
                    key, AgentProviderOptionIssueKind.Unknown, $"Provider '{descriptor.Name}' has no setting '{key}'."));
                continue;
            }

            if (!IsOverridable(parameter))
            {
                issues.Add(new AgentProviderOptionIssue(
                    parameter.Name,
                    AgentProviderOptionIssueKind.NotOverridable,
                    $"'{parameter.DisplayName}' cannot be set per agent."));
                continue;
            }

            if (isHostPinned?.Invoke(parameter.Name) == true)
            {
                issues.Add(new AgentProviderOptionIssue(
                    parameter.Name,
                    AgentProviderOptionIssueKind.HostPinned,
                    $"'{parameter.DisplayName}' is fixed by host configuration and cannot be set per agent."));
                continue;
            }

            var value = Normalize(parameter, rawValue.Trim());
            if (ModuleParameterTypes.Validate(parameter, value) is { } problem)
            {
                issues.Add(new AgentProviderOptionIssue(parameter.Name, AgentProviderOptionIssueKind.Invalid, problem));
                continue;
            }

            if (parameter.AgentOverrideCeiling
                && effective is not null
                && effective.TryGetValue(parameter.Name, out var limitText)
                && TryNumber(limitText, out var limit)
                && TryNumber(value, out var requested)
                && requested > limit)
            {
                var message = $"'{parameter.DisplayName}' may not exceed the provider value {limitText}.";
                issues.Add(new AgentProviderOptionIssue(parameter.Name, AgentProviderOptionIssueKind.AboveLimit, message));
                if (ceiling == AgentProviderCeilingBehavior.Clamp)
                {
                    applied[parameter.Name] = limitText;
                }

                continue;
            }

            applied[parameter.Name] = value;
        }

        return new AgentProviderOptionEvaluation(applied, issues);
    }

    /// <summary>
    /// A stable text of the options, sorted by key: the part of a client cache key that separates two agents with different
    /// overrides. Empty for no options, so an agent without overrides keeps the key it always had.
    /// </summary>
    public static string CanonicalKey(IReadOnlyDictionary<string, string>? applied)
    {
        if (applied is null || applied.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(
            '\u001f',
            applied.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
    }

    /// <summary>The options as <c>Key=Value</c> pairs for a trace tag or log; values are non-secret by construction.</summary>
    public static string Describe(IReadOnlyDictionary<string, string>? applied)
        => applied is null || applied.Count == 0
            ? string.Empty
            : string.Join(
                ';', applied.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));

    private static string Normalize(ModuleParameterDefinition parameter, string value)
    {
        switch (ModuleParameterTypes.Resolve(parameter))
        {
            case ModuleParameterType.Bool when bool.TryParse(value, out var flag):
                return flag ? "true" : "false";
            case ModuleParameterType.Enum when parameter.AllowedValues?.FirstOrDefault(
                option => string.Equals(option.Value, value, StringComparison.OrdinalIgnoreCase)) is { } match:
                return match.Value;
            case ModuleParameterType.Int when long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole):
                return whole.ToString(CultureInfo.InvariantCulture);
            case ModuleParameterType.Decimal when decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number):
                return number.ToString(CultureInfo.InvariantCulture);
            default:
                return value;
        }
    }

    private static bool TryNumber(string text, out decimal number)
        => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);

    private static string Truncate(string text) => text.Length <= 40 ? text : text[..40] + "...";
}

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

    /// <summary>Longest model id of a model-scoped option key, in characters.</summary>
    public const int MaxModelIdLength = 160;

    /// <summary>
    /// Separates the parameter name from the model id in a model-scoped key (<c>Temperature|claude-opus-4</c>). A key without it
    /// applies to every model of the provider, which is how options were always stored. A parameter name never contains it.
    /// </summary>
    public const char ModelScopeSeparator = '|';

    /// <summary>The key of <paramref name="parameter"/> when it applies to <paramref name="modelId"/> only.</summary>
    public static string ScopedKey(string parameter, string modelId)
        => $"{parameter.Trim()}{ModelScopeSeparator}{modelId.Trim()}";

    /// <summary>
    /// Splits an option key into the parameter name and the model id it is scoped to (null for a key that applies to every model).
    /// </summary>
    public static (string Parameter, string? ModelId) SplitKey(string? key)
    {
        var text = key?.Trim() ?? string.Empty;
        var at = text.IndexOf(ModelScopeSeparator);
        return at < 0
            ? (text, null)
            : (text[..at].Trim(), text[(at + 1)..].Trim());
    }

    /// <summary>
    /// The options that apply when the agent runs <paramref name="modelId"/>: the keys without a model scope, with the keys scoped to
    /// that model (matched without regard to case) over them. A key scoped to another model is left out. Null when nothing applies.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? ForModel(IReadOnlyDictionary<string, string>? options, string? modelId)
    {
        if (options is not { Count: > 0 })
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in options)
        {
            var (parameter, scope) = SplitKey(key);
            if (scope is null && parameter.Length > 0)
            {
                result[parameter] = value;
            }
        }

        foreach (var (key, value) in options)
        {
            var (parameter, scope) = SplitKey(key);
            if (scope is not null && parameter.Length > 0
                && !string.IsNullOrWhiteSpace(modelId)
                && string.Equals(scope, modelId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                result[parameter] = value;
            }
        }

        return result.Count == 0 ? null : result;
    }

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
    /// dropped silently. A key is matched to the descriptor's parameter name without regard to case; a key scoped to a model
    /// (<see cref="ScopedKey"/>) is checked like the parameter it names and keeps its scope in <see cref="AgentProviderOptionEvaluation.Applied"/>.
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
            var (key, scope) = SplitKey(rawKey);
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                continue;
            }

            if (key.Length == 0 || key.Length > 64 || rawValue.Length > MaxValueLength
                || (scope is not null && (scope.Length == 0 || scope.Length > MaxModelIdLength)))
            {
                issues.Add(new AgentProviderOptionIssue(
                    key, AgentProviderOptionIssueKind.TooLarge, $"'{Truncate(rawKey?.Trim() ?? string.Empty)}' has an empty or too long key or value."));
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

            var appliedKey = scope is null ? parameter.Name : ScopedKey(parameter.Name, scope);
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
                    applied[appliedKey] = limitText;
                }

                continue;
            }

            applied[appliedKey] = value;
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

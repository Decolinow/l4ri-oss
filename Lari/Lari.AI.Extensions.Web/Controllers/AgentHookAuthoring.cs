using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lari.AI.Api.Controllers;

/// <summary>One hook in a create or update agent request. Shell text is never accepted: command hooks name an id.</summary>
public sealed record SaveAgentHookRequest(
    string Name,
    [property: JsonConverter(typeof(NamedEnumConverter<AgentRunEventType>))] AgentRunEventType EventType,
    [property: JsonConverter(typeof(NamedEnumConverter<HookActionType>))] HookActionType ActionType = HookActionType.ExecuteTool,
    string Target = "",
    bool IsEnabled = true,
    string? Condition = null,
    Dictionary<string, JsonElement>? Arguments = null);

/// <summary>The outcome of validating the <c>hooks</c> list of an agent request.</summary>
public sealed record AgentHookAuthoringResult(
    IReadOnlyList<AgentHookDefinition>? Hooks,
    string? Error,
    bool Forbidden)
{
    /// <summary>True when validation found no problem (<see cref="Error"/> is <c>null</c>); <see cref="Hooks"/> is then the mapped list.</summary>
    public bool IsValid => Error is null;
}

/// <summary>
/// Validates and maps hooks authored through the admin API. Pure: the caller supplies the tools visible to
/// the tenant and the host's command allowlist, so nothing is read from storage here.
/// </summary>
public static class AgentHookAuthoring
{
    /// <summary>Most hooks one agent can have.</summary>
    public const int MaxHooksPerAgent = 10;
    /// <summary>Longest hook name, in characters, after trimming.</summary>
    public const int MaxNameLength = 100;
    /// <summary>Largest size of a tool hook's arguments, in bytes (8 KiB), counted as the UTF-8 size of each key and each raw JSON value (plus 4 bytes of overhead per member).</summary>
    public const int MaxArgumentsBytes = 8 * 1024;
    /// <summary>Container levels allowed in arguments, the top-level object counting as the first.</summary>
    public const int MaxArgumentsDepth = 5;

    private static readonly HashSet<AgentRunEventType> PerDeltaEvents =
    [
        AgentRunEventType.OutputDeltaProduced,
        AgentRunEventType.ReasoningDeltaProduced
    ];

    /// <summary>The events that report a hook's own run. A hook bound to them would run on its own reports, so they are refused.</summary>
    private static readonly HashSet<AgentRunEventType> HookReportEvents =
    [
        AgentRunEventType.HookStarted,
        AgentRunEventType.HookCompleted,
        AgentRunEventType.HookFailed
    ];

    /// <summary>
    /// True when a hook may be bound to <paramref name="eventType"/>: a defined value that is neither published once per streamed chunk (output and
    /// reasoning deltas) nor one of the hook-report events (<c>HookStarted</c>, <c>HookCompleted</c>, <c>HookFailed</c>).
    /// </summary>
    /// <param name="eventType">Event type to test.</param>
    public static bool IsAuthorableEventType(AgentRunEventType eventType)
        => Enum.IsDefined(eventType) && !PerDeltaEvents.Contains(eventType) && !HookReportEvents.Contains(eventType);

    /// <summary>
    /// Validates a request's hook list and maps it to hook definitions. A <c>null</c> or empty list is valid and yields no hooks. The first problem
    /// found is reported as <see cref="AgentHookAuthoringResult.Error"/>; names are trimmed and must be unique per agent (ignoring case), at most
    /// <see cref="MaxHooksPerAgent"/> hooks are allowed, conditions must parse, and tool hooks must name a tenant tool that does not require approval
    /// (its canonical name is stored). Command hooks are refused with <see cref="AgentHookAuthoringResult.Forbidden"/> set when the tenant has not
    /// opted in, take no arguments and must name a command id on the allowlist.
    /// </summary>
    /// <param name="requests">The hooks of the request; may be <c>null</c>.</param>
    /// <param name="tenantTools">Tools visible to the tenant, used to resolve tool hooks.</param>
    /// <param name="allowlist">The host's command allowlist; <c>null</c> means no command id is registered.</param>
    /// <param name="options">Hook authoring options; <c>null</c> means command hooks are not enabled for any tenant.</param>
    /// <param name="tenantId">Tenant the hooks are authored for, used to check the command hook opt-in.</param>
    /// <returns>The mapped hooks, or the error (and whether it is a permission refusal rather than a validation error).</returns>
    public static AgentHookAuthoringResult Validate(
        IReadOnlyList<SaveAgentHookRequest>? requests,
        IReadOnlyList<ToolDescriptor> tenantTools,
        HookCommandAllowlist? allowlist,
        HookAuthoringOptions? options,
        string tenantId)
    {
        if (requests is null || requests.Count == 0)
        {
            return new AgentHookAuthoringResult([], null, false);
        }

        if (requests.Count > MaxHooksPerAgent)
        {
            return Fail($"An agent can have at most {MaxHooksPerAgent} hooks.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hooks = new List<AgentHookDefinition>(requests.Count);
        foreach (var request in requests)
        {
            if (request is null)
            {
                return Fail("A hook entry is empty.");
            }

            var name = request.Name?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                return Fail("Each hook needs a name.");
            }

            if (name.Length > MaxNameLength)
            {
                return Fail($"A hook name is longer than {MaxNameLength} characters.");
            }

            if (!names.Add(name))
            {
                return Fail($"Hook name '{name}' is used more than once. Names are unique per agent, ignoring case.");
            }

            if (!Enum.IsDefined(request.EventType))
            {
                return Fail($"Hook '{name}' has an unknown event type.");
            }

            if (PerDeltaEvents.Contains(request.EventType))
            {
                return Fail(
                    $"Hook '{name}': event type '{request.EventType}' is published once per streamed chunk and cannot be used in an authored hook.");
            }

            if (HookReportEvents.Contains(request.EventType))
            {
                return Fail(
                    $"Hook '{name}': event type '{request.EventType}' reports a hook's own run and cannot be used in an authored hook.");
            }

            if (!Enum.IsDefined(request.ActionType))
            {
                return Fail($"Hook '{name}' has an unknown action type.");
            }

            string? condition = null;
            if (!string.IsNullOrWhiteSpace(request.Condition))
            {
                condition = request.Condition.Trim();
                if (condition.Length > HookConditionEvaluator.MaxLength)
                {
                    return Fail($"Hook '{name}': the condition is longer than {HookConditionEvaluator.MaxLength} characters.");
                }

                if (!HookConditionEvaluator.TryParse(condition, out _, out var conditionError))
                {
                    return Fail($"Hook '{name}': invalid condition. {conditionError}");
                }
            }

            var target = request.Target?.Trim() ?? string.Empty;
            if (target.Length == 0)
            {
                return Fail($"Hook '{name}' needs a target.");
            }

            IReadOnlyDictionary<string, object>? arguments = null;
            if (request.ActionType == HookActionType.ExecuteTool)
            {
                var tool = tenantTools.FirstOrDefault(
                    candidate => string.Equals(candidate.Name, target, StringComparison.OrdinalIgnoreCase));
                if (tool is null)
                {
                    return Fail($"Hook '{name}': the tool '{target}' does not exist in this tenant.");
                }

                if (tool.EffectiveRequiresApproval)
                {
                    return Fail($"Hook '{name}': the tool '{tool.Name}' requires approval and cannot run from a hook.");
                }

                target = tool.Name;
                var convert = ConvertArguments(request.Arguments);
                if (convert.Error is not null)
                {
                    return Fail($"Hook '{name}': {convert.Error}");
                }

                arguments = convert.Arguments;
            }
            else
            {
                // Command hooks run operator-owned shell text with the host's rights: opt-in per tenant.
                if (options is null || !options.AllowsCommandHooks(tenantId))
                {
                    return new AgentHookAuthoringResult(
                        null,
                        "Command hooks are not enabled for this tenant.",
                        Forbidden: true);
                }

                if (request.Arguments is { Count: > 0 })
                {
                    return Fail($"Hook '{name}': command hooks take no arguments.");
                }

                if (allowlist is null || !allowlist.Contains(target))
                {
                    return Fail($"Hook '{name}': the command id is not registered on this host.");
                }
            }

            hooks.Add(new AgentHookDefinition(
                name,
                request.EventType,
                new HookAction(request.ActionType, target, arguments),
                request.IsEnabled,
                condition));
        }

        return new AgentHookAuthoringResult(hooks, null, false);
    }

    /// <summary>
    /// Converts request arguments to plain .NET values (<c>string</c>, <c>long</c>, <c>double</c>, <c>bool</c>,
    /// <c>null</c>, nested dictionaries and lists) so no <see cref="JsonElement"/> reaches storage.
    /// </summary>
    public static (IReadOnlyDictionary<string, object>? Arguments, string? Error) ConvertArguments(
        Dictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return (null, null);
        }

        var size = 2;
        foreach (var (key, value) in arguments)
        {
            size += System.Text.Encoding.UTF8.GetByteCount(key) + System.Text.Encoding.UTF8.GetByteCount(value.GetRawText()) + 4;
            if (size > MaxArgumentsBytes)
            {
                return (null, $"The arguments are larger than {MaxArgumentsBytes / 1024} KiB.");
            }
        }

        var result = new Dictionary<string, object>(arguments.Count, StringComparer.Ordinal);
        foreach (var (key, value) in arguments)
        {
            if (!TryConvert(value, 1, out var converted, out var error))
            {
                return (null, error);
            }

            result[key] = converted!;
        }

        return (result, null);
    }

    private static bool TryConvert(JsonElement element, int depth, out object? converted, out string? error)
    {
        error = null;
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                converted = element.GetString();
                return true;
            case JsonValueKind.True:
                converted = true;
                return true;
            case JsonValueKind.False:
                converted = false;
                return true;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                converted = null;
                return true;
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var integer))
                {
                    converted = integer;
                    return true;
                }

                var number = element.GetDouble();
                if (double.IsNaN(number) || double.IsInfinity(number))
                {
                    converted = null;
                    error = "An argument number is out of range.";
                    return false;
                }

                converted = number;
                return true;
            case JsonValueKind.Array:
            {
                if (depth + 1 > MaxArgumentsDepth)
                {
                    converted = null;
                    error = $"The arguments are nested deeper than {MaxArgumentsDepth} levels.";
                    return false;
                }

                var list = new List<object?>();
                foreach (var item in element.EnumerateArray())
                {
                    if (!TryConvert(item, depth + 1, out var child, out error))
                    {
                        converted = null;
                        return false;
                    }

                    list.Add(child);
                }

                converted = list;
                return true;
            }
            case JsonValueKind.Object:
            {
                if (depth + 1 > MaxArgumentsDepth)
                {
                    converted = null;
                    error = $"The arguments are nested deeper than {MaxArgumentsDepth} levels.";
                    return false;
                }

                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!TryConvert(property.Value, depth + 1, out var child, out error))
                    {
                        converted = null;
                        return false;
                    }

                    map[property.Name] = child;
                }

                converted = map;
                return true;
            }
            default:
                converted = null;
                error = "An argument value is not supported.";
                return false;
        }
    }

    private static AgentHookAuthoringResult Fail(string error) => new(null, error, Forbidden: false);
}

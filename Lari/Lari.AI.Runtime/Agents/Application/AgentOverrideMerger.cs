using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Tools.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// Merges a host agent definition with a tenant's field-level override (<see cref="AgentOverride"/>) and computes the patch
/// between a host definition and an edited one.
///
/// Only the fields in <see cref="FieldNames"/> can be overridden. Identity (<c>Id</c>, <c>TenantId</c>), the name (agents are
/// looked up by name), <c>Kind</c>, <c>OwnerModule</c> and the delegation mode (the DefaultAgent's routing contract) always come
/// from the host. Everything else that an administrator may edit on a tenant agent may be overridden here, including roles,
/// approval and risk: the person editing is already the tenant's administrator, and the host's own definition (and the
/// reset) is one click away.
/// </summary>
public static class AgentOverrideMerger
{
    private sealed record Field(
        string Name,
        Func<AgentDefinition, object?> Get,
        Func<AgentDefinition, JsonElement, AgentDefinition> Set,
        Func<AgentDefinition, AgentDefinition, bool>? SameValue = null);

    private static readonly JsonSerializerOptions Json = new();

    private static Field Plain<T>(
        string name, Func<AgentDefinition, T> get, Func<AgentDefinition, T, AgentDefinition> set)
        => new(
            name,
            agent => get(agent),
            (agent, element) => set(agent, element.Deserialize<T>(Json)!));

    private static readonly Field[] Fields =
    [
        Plain("description", a => a.Description, (a, v) => a with { Description = v }),
        Plain("systemPrompt", a => a.SystemPrompt, (a, v) => a with { SystemPrompt = v }),
        Plain("executionKind", a => a.ExecutionKind, (a, v) => a with { ExecutionKind = v }),
        Plain<string?>("executionProfileId", a => a.ExecutionProfileId, (a, v) => a with { ExecutionProfileId = v }),
        Plain<string?>("providerConnectionId", a => a.ProviderConnectionId, (a, v) => a with { ProviderConnectionId = v }),
        Plain("chatClientName", a => a.ChatClientName, (a, v) => a with { ChatClientName = v }),
        Plain("modelId", a => a.ModelId, (a, v) => a with { ModelId = v }),
        Plain("fallbackModels", a => a.FallbackModels.ToList(), (a, v) => a with { FallbackModels = v }),
        Plain<float?>("temperature", a => a.Temperature, (a, v) => a with { Temperature = v }),
        Plain<float?>("topP", a => a.TopP, (a, v) => a with { TopP = v }),
        Plain<int?>("topK", a => a.TopK, (a, v) => a with { TopK = v }),
        Plain<int?>("maxOutputTokens", a => a.MaxOutputTokens, (a, v) => a with { MaxOutputTokens = v }),
        Plain<int?>("maxIterations", a => a.MaxIterations, (a, v) => a with { MaxIterations = v }),
        Plain<int?>("maxToolCalls", a => a.MaxToolCalls, (a, v) => a with { MaxToolCalls = v }),
        Plain<int?>("maxRunSeconds", a => a.MaxRunSeconds, (a, v) => a with { MaxRunSeconds = v }),
        Plain<decimal?>("maxRunCostUsd", a => a.MaxRunCostUsd, (a, v) => a with { MaxRunCostUsd = v }),
        Plain<int?>("maxDelegationDepth", a => a.MaxDelegationDepth, (a, v) => a with { MaxDelegationDepth = v }),
        Plain<int?>("maxToolSeconds", a => a.MaxToolSeconds, (a, v) => a with { MaxToolSeconds = v }),
        Plain<List<AgentToolLimit>?>(
            "toolLimits",
            a => a.ToolLimits is { Count: > 0 } ? a.ToolLimits.ToList() : null,
            (a, v) => a with { ToolLimits = v }),
        Plain<AgentResponseSchema?>("responseSchema", a => a.ResponseSchema, (a, v) => a with { ResponseSchema = v }),
        Plain("isEnabled", a => a.IsEnabled, (a, v) => a with { IsEnabled = v }),
        Plain("replyLanguage", a => a.ReplyLanguage, (a, v) => a with { ReplyLanguage = v }),
        Plain("disabledChannels", a => a.DisabledChannels.ToList(), (a, v) => a with { DisabledChannels = v }),
        Plain<ReasoningEffort?>("reasoningEffort", a => a.ReasoningEffort, (a, v) => a with { ReasoningEffort = v }),
        Plain<ReasoningOutput?>("reasoningOutput", a => a.ReasoningOutput, (a, v) => a with { ReasoningOutput = v }),
        Plain("timeContext", a => a.TimeContext, (a, v) => a with { TimeContext = v }),
        Plain("allowCodeExecution", a => a.AllowCodeExecution, (a, v) => a with { AllowCodeExecution = v }),
        Plain<int?>("taskBudgetTokens", a => a.TaskBudgetTokens, (a, v) => a with { TaskBudgetTokens = v }),
        Plain<AgentOutcome?>("outcome", a => a.Outcome, (a, v) => a with { Outcome = v }),
        Plain("allowPlans", a => a.AllowPlans, (a, v) => a with { AllowPlans = v }),
        Plain("allowSelfDelegation", a => a.AllowSelfDelegation, (a, v) => a with { AllowSelfDelegation = v }),
        Plain("allowDelegationContinuation", a => a.AllowDelegationContinuation, (a, v) => a with { AllowDelegationContinuation = v }),
        Plain("allowProblemReports", a => a.AllowProblemReports, (a, v) => a with { AllowProblemReports = v }),
        Plain("selfDelegationModels", a => a.SelfDelegationModels.ToList(), (a, v) => a with { SelfDelegationModels = v }),
        Plain<ToolExposureMode?>("toolExposureMode", a => a.ToolExposureMode, (a, v) => a with { ToolExposureMode = v }),
        Plain<Dictionary<string, string>?>(
            "providerOptions",
            a => a.ProviderOptions is { Count: > 0 } ? new Dictionary<string, string>(a.ProviderOptions) : null,
            (a, v) => a with { ProviderOptions = v }),
        Plain<List<AgentHookDefinition>>("hooks", a => a.Hooks.ToList(), (a, v) => a with { Hooks = v }),
        // The stored value is the resolved descriptors; two lists are the same when they name the same tools (the admin API
        // returns them in the tenant catalog order, not the order they were sent in).
        new Field(
            "toolNames",
            a => a.Tools.ToList(),
            (a, element) => a with { Tools = element.Deserialize<List<ToolDescriptor>>(Json)! },
            (host, edited) => host.Tools.Select(t => t.Name).Order(StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(edited.Tools.Select(t => t.Name).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase)),
        // An absent tool override and an empty one mean the same thing.
        new Field(
            "skillBindings",
            a => a.SkillBindings.ToList(),
            (a, element) => a with { SkillBindings = element.Deserialize<List<AgentSkillBinding>>(Json)! },
            (host, edited) => host.SkillBindings
                .Select(SkillSignature)
                .SequenceEqual(edited.SkillBindings.Select(SkillSignature), StringComparer.Ordinal)),
        Plain("delegationTargetIds", a => a.DelegationTargets.ToList(), (a, v) => a with { DelegationTargets = v }),
        Plain("knowledgeBases", a => a.KnowledgeBases.ToList(), (a, v) => a with { KnowledgeBases = v }),
        Plain("tags", a => a.Tags.ToList(), (a, v) => a with { Tags = v }),
        Plain<Guid?>("ragPolicyId", a => a.RagPolicyId, (a, v) => a with { RagPolicyId = v }),
        Plain<Guid?>("memoryPolicyId", a => a.MemoryPolicyId, (a, v) => a with { MemoryPolicyId = v }),
        Plain("risk", a => a.Risk, (a, v) => a with { Risk = v }),
        Plain("requiresApproval", a => a.RequiresApproval, (a, v) => a with { RequiresApproval = v }),
        Plain("requiredRoles", a => a.RequiredRoles.ToList(), (a, v) => a with { RequiredRoles = v }),
        Plain("requiredProfiles", a => a.RequiredProfiles.ToList(), (a, v) => a with { RequiredProfiles = v }),
    ];

    private static readonly IReadOnlyDictionary<string, Field> ByName =
        Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);

    /// <summary>The names (API names) of the fields an override may carry.</summary>
    public static IReadOnlyList<string> FieldNames { get; } = Fields.Select(field => field.Name).ToArray();

    /// <summary>
    /// The effective agent: <paramref name="host"/> with every field of <paramref name="value"/> applied. A field whose stored
    /// value cannot be read (an unknown name, a value of an older shape) is skipped, so a damaged override never breaks a run.
    /// The effective version id is derived from the host version and the override revision, so a run records the exact
    /// definition it started with.
    /// </summary>
    public static AgentDefinition Apply(AgentDefinition host, AgentOverride value)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(value);

        var effective = host;
        foreach (var (name, json) in value.Fields)
        {
            if (!ByName.TryGetValue(name, out var field))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(json);
                effective = field.Set(effective, document.RootElement);
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or NotSupportedException)
            {
                // Skipped: the host's value stays.
            }
        }

        return effective with { VersionId = EffectiveVersionId(host.VersionId, value.Revision) };
    }

    /// <summary>
    /// The patch that turns <paramref name="host"/> into <paramref name="edited"/>: the JSON of every overridable field whose
    /// value differs. Empty when the edit changes nothing the host has not already said.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Diff(AgentDefinition host, AgentDefinition edited)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(edited);

        var patch = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in Fields)
        {
            bool same;
            if (field.SameValue is not null)
            {
                same = field.SameValue(host, edited);
            }
            else if (field.Get(host) is string or null && field.Get(edited) is string or null)
            {
                // The editor trims text, and an empty text is no text: neither is a customization.
                same = string.Equals(
                    (field.Get(host) as string ?? string.Empty).Trim(),
                    (field.Get(edited) as string ?? string.Empty).Trim(),
                    StringComparison.Ordinal);
            }
            else
            {
                same = JsonSerializer.Serialize(field.Get(host), Json) == JsonSerializer.Serialize(field.Get(edited), Json);
            }

            if (!same)
            {
                patch[field.Name] = JsonSerializer.Serialize(field.Get(edited), Json);
            }
        }

        return patch;
    }

    private static string SkillSignature(AgentSkillBinding binding)
        => $"{binding.SkillKey.ToLowerInvariant()}|{binding.IsEnabled}|{binding.PreActivated}|{string.Join(',', (binding.ToolOverride ?? []).Select(tool => tool.ToLowerInvariant()))}";

    /// <summary>Version id of the effective agent: stable for one (host version, override revision) pair.</summary>
    public static AgentVersionId EffectiveVersionId(AgentVersionId hostVersion, int revision)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{hostVersion.Value:N}:{revision}"));
        return new AgentVersionId(new Guid(hash.AsSpan(0, 16)));
    }
}
